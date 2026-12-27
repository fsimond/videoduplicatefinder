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

namespace VDF.Core.Utils {
	/// <summary>
	/// Tells a deleted file from one whose drive or network share is not connected right now. The answers are
	/// kept per folder, so use one instance per operation and no longer.
	/// </summary>
	internal sealed class DriveCheck {
		internal enum State { Present, Deleted, Offline }
		internal enum Folder { Missing, Unreadable, Empty, Filled }

		readonly Dictionary<string, bool> roots = new(StringComparer.OrdinalIgnoreCase);
		readonly Dictionary<string, bool> folders = new(CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
		string[]? mounts;
		HashSet<string>? expectedMounts;

		/// <summary>Asks for the drive first: every look at a file on a server that is gone can take seconds.</summary>
		internal State Look(string path) =>
			!IsRootReady(path) ? State.Offline :
			File.Exists(path) ? State.Present :
			IsConnected(path) ? State.Deleted : State.Offline;

		/// <summary>True when the place a missing file was in is there, so the file really was deleted or moved.</summary>
		internal bool IsConnected(string path) {
			string? folder = Path.GetDirectoryName(path);
			if (string.IsNullOrEmpty(folder) || !IsRootReady(path))
				return false;
			if (!folders.TryGetValue(folder, out bool connected))
				folders[folder] = connected = IsFolderConnected(folder);
			return connected;
		}

		bool IsRootReady(string path) {
			string? root = Path.GetPathRoot(path);
			if (string.IsNullOrEmpty(root))
				return false;
			if (!roots.TryGetValue(root, out bool ready)) {
				try {
					ready = root.StartsWith(@"\\", StringComparison.Ordinal) ? Directory.Exists(root) : new DriveInfo(root).IsReady;
				}
				catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { }
				roots[root] = ready;
			}
			return ready;
		}

		bool IsFolderConnected(string folder) {
			string nearest = folder;
			Folder state;
			while ((state = Probe(nearest)) == Folder.Missing && Path.GetDirectoryName(nearest) is { Length: > 0 } parent)
				nearest = parent;
			// A junction or link whose target is gone, or a folder that may not be read.
			if (state is Folder.Missing or Folder.Unreadable)
				return false;

			if (CoreUtils.IsWindows)
				return Probe(Path.GetPathRoot(folder)!) != Folder.Empty;

			try {
				string real = FileUtils.ResolveSymlinks(nearest);
				mounts ??= DriveInfo.GetDrives().Select(d => d.Name).ToArray();
				expectedMounts ??= File.Exists("/etc/fstab") ? ParseFstab(File.ReadLines("/etc/fstab")) : [];
				return IsMounted(real.TrimEnd('/') + folder[nearest.TrimEnd('/').Length..], mounts, expectedMounts, Probe);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException) {
				return false;
			}
		}

		static Folder Probe(string folder) {
			try {
				using var entries = Directory.EnumerateFileSystemEntries(folder).GetEnumerator();
				return entries.MoveNext() ? Folder.Filled : Folder.Empty;
			}
			catch (DirectoryNotFoundException) {
				// The link itself is still there when what it leads to is not.
				return Directory.Exists(folder) || new DirectoryInfo(folder).LinkTarget != null ? Folder.Unreadable : Folder.Missing;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
				return Folder.Unreadable;
			}
		}

		/// <summary>
		/// Linux and macOS have a single root that is always there. A drive that is not connected shows as a missing
		/// or empty folder in a place where drives are mounted: one from /etc/fstab, one below the folders the
		/// desktops use, or one directly below the root, as in a Docker container started without its volume.
		/// A drive that is mounted but empty is most likely the wrong one, too: Docker creates a host folder that
		/// does not exist.
		/// </summary>
		internal static bool IsMounted(string folder, IEnumerable<string> mounts, IReadOnlySet<string> expectedMounts, Func<string, Folder> probe) {
			static bool Contains(string outer, string inner) => outer == "/" || inner == outer || inner.StartsWith(outer + "/", StringComparison.Ordinal);
			static string ParentOf(string path) => path.LastIndexOf('/') is > 0 and int end ? path[..end] : "/";

			string mount = mounts.Where(m => Contains(m, folder)).MaxBy(m => m.Length) ?? "/";
			if (mount != "/" && probe(mount) == Folder.Empty)
				return false;

			for (string place = folder; place != mount && place != "/"; place = ParentOf(place)) {
				string parent = ParentOf(place);
				bool isForDrives = parent == "/" || expectedMounts.Contains(place) ||
					// Not when that folder is itself on a mounted drive: then these are ordinary folders.
					(parent is "/mnt" or "/media" or "/run/media" or "/Volumes" && !Contains(parent, mount)) ||
					(ParentOf(parent) is "/media" or "/run/media" && !Contains(ParentOf(parent), mount));
				if (isForDrives && probe(place) is Folder.Missing or Folder.Empty)
					return false;
			}
			return true;
		}

		/// <summary>The second column of /etc/fstab, where a space is written as \040.</summary>
		internal static HashSet<string> ParseFstab(IEnumerable<string> lines) =>
			lines.Select(line => line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
				.Where(columns => columns.Length > 1 && !columns[0].StartsWith('#') && columns[1].StartsWith('/'))
				.Select(columns => columns[1].Replace("\\040", " ") is var path && path.Length > 1 ? path.TrimEnd('/') : path)
				.ToHashSet();
	}
}
