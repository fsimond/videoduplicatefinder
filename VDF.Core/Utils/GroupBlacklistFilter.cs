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

namespace VDF.Core.Utils {
	/// <summary>
	/// Pure helpers for the user-managed "not a match" group blacklist. The blacklist
	/// is a list of path-sets that the user has marked as not real duplicates; a group
	/// from a scan is considered blacklisted if some entry names both of every two
	/// current paths in the group.
	/// </summary>
	public static class GroupBlacklistFilter {
		/// <summary>
		/// Returns the set of GroupIds that are fully covered by the entries in
		/// <paramref name="blacklist"/>. Usually a single entry names every current path
		/// in the group: if the user marked {A,B,C} as not a match, a later scan finding
		/// only {A,B} as duplicates is still treated as not a match. Several entries can
		/// also do it together, see <see cref="NotAMatchMarks"/>.
		/// </summary>
		public static HashSet<Guid> ComputeBlacklistedGroupIds(
			IEnumerable<(Guid GroupId, string Path)> items,
			IReadOnlyList<HashSet<string>> blacklist) {

			if (blacklist == null || blacklist.Count == 0)
				return new HashSet<Guid>();

			var groupPaths = new Dictionary<Guid, List<string>>();
			foreach (var (gid, path) in items) {
				if (!groupPaths.TryGetValue(gid, out var list))
					groupPaths[gid] = list = new List<string>();
				list.Add(path);
			}

			var marks = new NotAMatchMarks(blacklist);
			var result = new HashSet<Guid>();
			foreach (var kv in groupPaths)
				if (marks.AllDiffer(kv.Value))
					result.Add(kv.Key);
			return result;
		}
	}
}
