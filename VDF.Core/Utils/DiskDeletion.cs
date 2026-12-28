// /*
//     Copyright (C) 2026 0x90d
//     This file is part of VideoDuplicateFinder
//     VideoDuplicateFinder is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published by
//     the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//     VideoDuplicateFinder is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//     You should have received a copy of the GNU Affero General Public License
//     along with VideoDuplicateFinder.  If not, see <http://www.gnu.org/licenses/>.
// */
//

using System.Linq;
using VDF.Core.ViewModels;

namespace VDF.Core.Utils {
	/// <summary>
	/// Deletes files, or replaces them with links, for the GUI, the web app and the command line alike. A file
	/// stays when no other copy of its group would be left, and when the trash it was meant for does not take it.
	/// </summary>
	internal static class DiskDeletion {
		/// <summary>Files per call of the Windows shell: few calls, but progress in between (#849).</summary>
		internal const int ChunkSize = 50;

		internal enum Mode { Trash, Permanently, SymbolicLink, HardLink }

		internal enum Outcome {
			/// <summary>The file is still on disk.</summary>
			Failed,
			/// <summary>Deleted, or replaced by a link, and checked on disk.</summary>
			Deleted,
			/// <summary>There was no file. For a whole batch that means an unavailable drive, so tell the user.</summary>
			Missing,
			/// <summary>The trash does not take the file. It is still on disk.</summary>
			NoTrash,
			/// <summary>None of the files that stay is another copy of it. It is still on disk.</summary>
			LastCopy,
		}

		/// <param name="Message">Why it failed, or what else the user should know.</param>
		internal readonly record struct Result(Outcome Outcome, string? Message = null);

		/// <summary>The file system, replaceable in tests.</summary>
		internal sealed record FileOperations(
			Func<string, bool> Exists,
			Action<string> Delete,
			Func<IReadOnlyList<string>, IReadOnlyList<Trash.Result>> MoveToTrash,
			Action<string, string, bool> ReplaceWithLink,
			Func<string, string, bool, bool> IsOtherCopy) {
			internal static readonly FileOperations Real =
				new(File.Exists, File.Delete, Trash.Move, DiskDeletion.ReplaceWithLink, HardLinkUtils.IsOtherCopy);
		}

		static StringComparer PathComparer => CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

		/// <summary>
		/// The files that can take the place of <paramref name="item"/>, for <see cref="Run"/>: those that stay and match
		/// it, because a group can contain files that match only some of the others. When there are none, a link has
		/// nothing to lead to. But a file that is to be deleted then was chosen by hand, so any file that stays will do.
		/// </summary>
		/// <param name="staying">The files of the group that stay. A link leads to the first one that can be used.</param>
		internal static IEnumerable<string> KeptFor(DuplicateItem item, IEnumerable<DuplicateItem> staying, Mode mode) {
			IEnumerable<DuplicateItem> matching = staying.Where(item.Matches);
			return (mode is Mode.SymbolicLink or Mode.HardLink || matching.Any() ? matching : staying).Select(d => d.Path);
		}

		/// <summary>
		/// Processes <paramref name="items"/> in order and reports each one as soon as it is done.
		/// </summary>
		/// <param name="keptOf">
		/// The files of the same group that stay (<see cref="KeptFor"/>). None means that the user chose the whole group, which is allowed.
		/// Otherwise at least one has to be there as another copy, checked right before the deletion; a file that
		/// is deleted in the same run does not count.
		/// </param>
		/// <param name="allowLastCopy">The user was asked and wants the file deleted anyway. Has no effect on links.</param>
		/// <param name="dryRun">Only checks: <see cref="Outcome.Deleted"/> then means that the file would be deleted.</param>
		internal static void Run<T>(IReadOnlyList<T> items, Mode mode, Func<T, string> pathOf, Func<T, IEnumerable<string>> keptOf,
				Action<T, Result> onDone, bool allowLastCopy = false, bool dryRun = false, FileOperations? files = null) {
			files ??= FileOperations.Real;
			bool asLink = mode is Mode.SymbolicLink or Mode.HardLink;
			var deleting = new HashSet<string>(items.Select(pathOf), PathComparer);
			var gone = new HashSet<string>(PathComparer); // a path can be part of two groups

			foreach (T[] chunk in items.Chunk(mode == Mode.Trash ? ChunkSize : 1)) {
				var results = new Result?[chunk.Length];
				var keptPaths = new string?[chunk.Length];
				for (int i = 0; i < chunk.Length; i++) {
					string path = pathOf(chunk[i]);
					try {
						if (!files.Exists(path)) {
							results[i] = new(gone.Contains(path) ? Outcome.Deleted : Outcome.Missing);
							continue;
						}
						var kept = keptOf(chunk[i]);
						bool isAnyKept = kept.Any();
						if (asLink && !isAnyKept) {
							results[i] = new(Outcome.Failed, "every file of the group is selected or does not match it, so there is none to link to");
						}
						else if (asLink || (isAnyKept && !allowLastCopy)) {
							keptPaths[i] = kept.FirstOrDefault(k => !deleting.Contains(k) && files.IsOtherCopy(path, k, !dryRun));
							if (keptPaths[i] == null)
								results[i] = new(Outcome.LastCopy);
						}
					}
					catch (Exception ex) {
						results[i] = new(Outcome.Failed, ex.Message);
					}
				}

				if (dryRun) {
					for (int i = 0; i < chunk.Length; i++)
						onDone(chunk[i], results[i] ?? new(Outcome.Deleted));
					continue;
				}

				if (mode == Mode.Trash) {
					var paths = chunk.Where((_, i) => results[i] == null).Select(pathOf).Distinct(PathComparer).ToList();
					var moved = new Dictionary<string, Trash.Result>(PathComparer);
					if (paths.Count > 0) {
						try {
							var answers = files.MoveToTrash(paths);
							for (int i = 0; i < paths.Count; i++)
								moved[paths[i]] = answers[i];
						}
						catch (Exception ex) {
							foreach (string path in paths)
								moved.TryAdd(path, new(Trash.Status.Failed, ex.Message));
						}
					}
					for (int i = 0; i < chunk.Length; i++)
						results[i] ??= moved[pathOf(chunk[i])] switch {
							{ Status: Trash.Status.Moved } r => new(Outcome.Deleted, r.Message),
							{ Status: Trash.Status.NoTrash } => new(Outcome.NoTrash),
							var r => new(Outcome.Failed, r.Message)
						};
				}

				for (int i = 0; i < chunk.Length; i++) {
					string path = pathOf(chunk[i]);
					try {
						if (results[i] == null) {
							if (asLink)
								files.ReplaceWithLink(path, keptPaths[i]!, mode == Mode.HardLink);
							else
								files.Delete(path);
							results[i] = new(Outcome.Deleted);
						}
						if (results[i]!.Value.Outcome == Outcome.Deleted && !asLink && files.Exists(path))
							results[i] = new(Outcome.Failed, "the file is still on disk although the deletion was reported as done");
						if (results[i]!.Value.Outcome == Outcome.Deleted)
							gone.Add(path);
					}
					catch (Exception ex) {
						results[i] = new(Outcome.Failed, ex.Message);
					}
					onDone(chunk[i], results[i]!.Value);
				}
			}
		}

		/// <summary>
		/// Puts a link to <paramref name="keptPath"/> in the place of <paramref name="path"/>. The link is made
		/// under another name and tried out first, so the file survives when links do not work here: no
		/// permission for symbolic links, another drive for hard links, a file system without links.
		/// </summary>
		internal static void ReplaceWithLink(string path, string keptPath, bool hardLink) {
			path = Path.GetFullPath(path);
			// A link to a link would break when the one in the middle goes.
			string target = File.ResolveLinkTarget(keptPath, returnFinalTarget: true)?.FullName ?? Path.GetFullPath(keptPath);
			string link = Path.Combine(Path.GetDirectoryName(path)!, $".vdf-{Guid.NewGuid():N}.tmp");
			try {
				if (hardLink)
					HardLinkUtils.CreateHardLink(link, target);
				else
					File.CreateSymbolicLink(link, target);
				using (var linked = new FileStream(link, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
				using (var original = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
					if (linked.Length != original.Length)
						throw new IOException($"The link does not lead to '{target}'.");
				File.Move(link, path, overwrite: true);
			}
			finally {
				// Still there after an error, and on Unix when both already were links to the same data.
				if (File.Exists(link))
					File.Delete(link);
			}
		}
	}
}
