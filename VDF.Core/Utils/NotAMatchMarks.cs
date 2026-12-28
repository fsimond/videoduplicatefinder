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
	/// What the user has marked as "not a match". A mark names the files of a group as it was then and says that
	/// every two of them differ, which stays true when the group changes. Keeps the marks as they are when it is made.
	/// </summary>
	public sealed class NotAMatchMarks {
		readonly Dictionary<string, List<int>> marksOf;

		public NotAMatchMarks(IReadOnlyList<HashSet<string>> marks) {
			marksOf = new(marks.FirstOrDefault()?.Comparer ?? PathComparer.ForCurrentPlatform);
			for (int i = 0; i < marks.Count; i++)
				foreach (string path in marks[i]) {
					if (!marksOf.TryGetValue(path, out List<int>? own))
						marksOf[path] = own = new(1);
					own.Add(i);
				}
		}

		/// <summary>The numbers of the marks that name a file, in ascending order.</summary>
		internal IReadOnlyList<int> Of(string path) => marksOf.TryGetValue(path, out List<int>? own) ? own : [];

		/// <summary>Whether the user said that these two files differ.</summary>
		public bool Differ(string a, string b) => HaveCommon(Of(a), Of(b));

		/// <summary>Whether one of the marks of a file (<see cref="Of"/>) names the other one too.</summary>
		internal static bool HaveCommon(IReadOnlyList<int> a, IReadOnlyList<int> b) {
			for (int i = 0, j = 0; i < a.Count && j < b.Count;) {
				if (a[i] == b[j])
					return true;
				if (a[i] < b[j]) i++;
				else j++;
			}
			return false;
		}

		/// <summary>Whether the user said so about every two files of a group. Of a single file: whether it is marked at all.</summary>
		public bool AllDiffer(IReadOnlyList<string> group) {
			var marks = new IReadOnlyList<int>[group.Count];
			for (int i = 0; i < marks.Length; i++)
				if ((marks[i] = Of(group[i])).Count == 0)
					return false;
			// Mostly, one mark names them all.
			if (marks[0].Any(mark => Array.TrueForAll(marks, own => own.Contains(mark))))
				return true;
			for (int i = 1; i < marks.Length; i++)
				for (int j = 0; j < i; j++)
					if (!HaveCommon(marks[i], marks[j]))
						return false;
			return true;
		}

		/// <summary>The files that the user marked together with another file of their group.</summary>
		public HashSet<T> FindMarked<T>(IEnumerable<T> files, Func<T, Guid> getGroup, Func<T, string> getPath) {
			var marked = new HashSet<T>();
			var firstFiles = new Dictionary<(Guid Group, int Mark), T>();
			foreach (T file in files)
				foreach (int mark in Of(getPath(file)))
					if (!firstFiles.TryAdd((getGroup(file), mark), file)) {
						marked.Add(firstFiles[(getGroup(file), mark)]);
						marked.Add(file);
					}
			return marked;
		}
	}
}
