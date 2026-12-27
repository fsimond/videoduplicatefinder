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
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.Core {
	public partial class ScanEngine {
		static bool AreSameEntry(string path, string otherPath) =>
			HardLinkUtils.TryGetIdentity(path, out var a) && HardLinkUtils.TryGetIdentity(otherPath, out var b) &&
			HardLinkUtils.CompareEntries(path, a, otherPath, b) == HardLinkUtils.SameEntry.Yes;

		/// <summary>
		/// A file that is reached through two paths (junction, symbolic link, mapped drive and network path, folder
		/// mounted twice) is not a duplicate of itself: deleting one of the two would delete the only copy.
		/// Keeps one path per file in every group, and no group with a single file.
		/// Hard links stay, they are the business of <see cref="Settings.ExcludeHardLinks"/>.
		/// </summary>
		internal void DropSecondPathsToOneFile() {
			int dropped = 0;
			foreach (var group in Duplicates.GroupBy(d => d.GroupId).ToList()) {
				var members = group.ToList();
				// Another path to the same folder ends in the same file name. Only a file that is a link itself can
				// have another one, so the disk is not asked about any other file.
				bool hasLink = members.Exists(d => DatabaseUtils.FindByPath(d.Path)?.Flags.Has(EntryFlags.ReparsePoint) == true);
				var suspects = members.GroupBy(d => hasLink ? string.Empty : Path.GetFileName(d.Path), StringComparer.OrdinalIgnoreCase)
					.Where(sameName => sameName.Skip(1).Any())
					.ToList();

				foreach (var suspect in suspects) {
					var known = new List<(DuplicateItem Item, HardLinkUtils.FileIdentity Identity)>();
					// The first path of a file stays, so the best one goes first.
					foreach (var (item, identity) in suspect
						.Select(d => (Item: d, Found: HardLinkUtils.TryGetIdentity(d.Path, out var identity), Identity: identity))
						.Where(d => d.Found)
						.Select(d => (d.Item, d.Identity))
						.OrderBy(d => d.Item.Path.StartsWith(@"\\", StringComparison.Ordinal))
						.ThenBy(d => !IsDirectPath(d.Item.Path, d.Identity))
						.ThenBy(d => d.Item.Path.Length)
						.ThenBy(d => d.Item.Path, StringComparer.Ordinal)) {
						int first = known.FindIndex(k => HardLinkUtils.CompareEntries(k.Item.Path, k.Identity, item.Path, identity) == HardLinkUtils.SameEntry.Yes);
						if (first < 0) {
							known.Add((item, identity));
							continue;
						}
						Duplicates.Remove(item);
						members.Remove(item);
						if (++dropped <= 20)
							Logger.Instance.Info($"Not a duplicate, the same file through another path: '{item.Path}' is '{known[first].Item.Path}'");
					}
				}
				if (members.Count == 1)
					Duplicates.Remove(members[0]);
			}
			if (dropped > 20)
				Logger.Instance.Info($"{dropped:N0} paths in total lead to a file that is in its group already.");
		}

		/// <summary>True for a path without a junction or link in it.</summary>
		static bool IsDirectPath(string path, in HardLinkUtils.FileIdentity identity) {
			if (identity.FinalPath != null)
				return identity.FinalPath.EndsWith(path.StartsWith(@"\\", StringComparison.Ordinal) ? path[1..] : path, StringComparison.OrdinalIgnoreCase);
			if (CoreUtils.IsWindows)
				return true;
			try { return FileUtils.ResolveSymlinks(path) == path; }
			catch (IOException) { return false; }
		}
	}
}
