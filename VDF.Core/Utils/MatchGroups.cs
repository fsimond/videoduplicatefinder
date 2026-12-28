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

	/// <summary>A match of a file: the number of the other file, how far apart the two are, and how they match.</summary>
	internal readonly record struct FileMatch(int Other, float Difference, DuplicateFlags Flags) : IComparable<FileMatch> {
		/// <summary>
		/// Best first; the number of the other file settles ties. Matches that only the AI found come last: the
		/// pictures themselves are too different, and their difference is measured in another way.
		/// </summary>
		public int CompareTo(FileMatch match) {
			int order = Flags.HasFlag(DuplicateFlags.AiMatched).CompareTo(match.Flags.HasFlag(DuplicateFlags.AiMatched));
			if (order == 0) order = Difference.CompareTo(match.Difference);
			return order != 0 ? order : Other.CompareTo(match.Other);
		}
	}

	/// <summary>
	/// The matches found by a comparison, for each file. All its threads add to them. Of each file only the best
	/// ones are kept, whatever the order in which they are found: 100,000 similar pictures, as cameras take them,
	/// have five billion matches.
	/// </summary>
	internal sealed class FileMatches(int files) {
		internal const int KeptPerFile = 64;
		readonly List<FileMatch>?[] matches = new List<FileMatch>?[files];

		/// <summary>The kept matches of a file, the best one first.</summary>
		public IReadOnlyList<FileMatch> Of(int file) => matches[file] ?? [];

		public void Add(int a, int b, float difference, DuplicateFlags flags) {
			Add(a, new FileMatch(b, difference, flags));
			Add(b, new FileMatch(a, difference, flags));
		}

		void Add(int file, FileMatch match) {
			List<FileMatch>? list = Volatile.Read(ref matches[file]);
			if (list == null) {
				var added = new List<FileMatch>();
				list = Interlocked.CompareExchange(ref matches[file], added, null) ?? added;
			}
			lock (list) {
				if (list.Count == KeptPerFile) {
					if (match.CompareTo(list[^1]) >= 0)
						return;
					list.RemoveAt(list.Count - 1);
				}
				list.Insert(~list.BinarySearch(match), match);
			}
		}

		/// <summary>Every match that at least one of its files kept, the best one first.</summary>
		public List<(int File, FileMatch Match)> InOrder() {
			var all = new List<(int File, FileMatch Match)>();
			for (int file = 0; file < matches.Length; file++)
				foreach (FileMatch match in Of(file)) {
					FileMatch reverse = match with { Other = file };
					if (file < match.Other)
						all.Add((file, match));
					else if (matches[match.Other]!.BinarySearch(reverse) < 0) // the other file has enough better ones
						all.Add((match.Other, reverse));
				}
			all.Sort((x, y) => x.Match.CompareTo(y.Match) is var order && order != 0 ? order : x.File.CompareTo(y.File));
			return all;
		}
	}

	/// <summary>
	/// Puts files that match into groups, the best matches first, so that the same files give the same groups.
	/// <para>
	/// A matches B and B matches C, but A does not match C: joined by such pairs alone, a group grows into a chain
	/// of files that have nothing in common. So two groups only become one when all of their files are alike.
	/// What is left over then, C, joins the group with which it has the most in common.
	/// </para>
	/// </summary>
	/// <param name="files">The files are numbers from 0 on. Their order settles ties, so it must not vary.</param>
	/// <param name="alike">Whether two files match or cannot be compared.</param>
	internal sealed class MatchGroups(int files, Func<int, int, bool> alike) {
		internal const int SampleSize = 32;

		sealed class Group {
			public readonly List<int> Files = new();
			/// <summary>Groups that it does not become one with, however much they grow.</summary>
			public readonly HashSet<Group> Rejected = new();
			public int LeftOvers;
		}

		/// <summary>For each file with a match; at first, it is alone in there.</summary>
		readonly Group?[] groupOf = new Group?[files];

		/// <summary>The groups in the order of their first files, and the files of each in their order.</summary>
		public List<int[]> ToList() => groupOf.OfType<Group>().Where(g => g.Files.Count > 1).Distinct().Select(g => g.Files.Order().ToArray()).ToList();

		/// <summary>Of a large group, some files are enough to tell what the others are like.</summary>
		public static IReadOnlyList<int> Sample(IReadOnlyList<int> group, int size = SampleSize) => group.Count <= size ? group :
			Enumerable.Range(0, size).Select(i => group[(int)((long)i * group.Count / size)]).ToList();

		/// <param name="matches">The best one first.</param>
		/// <param name="requiredShare">How many of the pairs between two groups must be alike to join them.</param>
		public void Join(IEnumerable<(int File, FileMatch Match)> matches, double requiredShare) {
			foreach (Group? group in groupOf)
				group?.Rejected.Clear(); // by another share
			foreach (var (file, match) in matches) {
				Group a = groupOf[file] ??= new Group { Files = { file } }, b = groupOf[match.Other] ??= new Group { Files = { match.Other } };
				if (a == b || a.Rejected.Contains(b))
					continue;
				if (!AreAlike(a, b, requiredShare)) {
					a.Rejected.Add(b);
					b.Rejected.Add(a);
					continue;
				}
				if (a.Files.Count < b.Files.Count)
					(a, b) = (b, a);
				a.Files.AddRange(b.Files);
				foreach (int joined in b.Files)
					groupOf[joined] = a;
				foreach (Group other in b.Rejected) {
					other.Rejected.Remove(b);
					other.Rejected.Add(a);
					a.Rejected.Add(other);
				}
			}
		}

		bool AreAlike(Group a, Group b, double requiredShare) {
			IReadOnlyList<int> someOfA = Sample(a.Files), someOfB = Sample(b.Files);
			int mayDiffer = (int)(someOfA.Count * someOfB.Count * (1 - requiredShare));
			foreach (int x in someOfA)
				foreach (int y in someOfB)
					if (!alike(x, y) && --mayDiffer < 0)
						return false;
			return true;
		}

		/// <summary>
		/// Puts each file that is still alone, because it is not like all files of the groups of its matches, into
		/// one of these groups. Otherwise it would be missing from the results. A group takes at most as many of
		/// them as it had files: a picture that shows next to nothing can match hundreds of others that have
		/// nothing in common.
		/// </summary>
		/// <param name="mayJoin">Whether a file may join these ones.</param>
		/// <returns>How many files joined a group, and how many are missing.</returns>
		public (int Joined, int Missing) AddLeftOvers(FileMatches[] matches, Func<int, IReadOnlyList<int>, bool> mayJoin) {
			var leftOvers = new List<(int File, FileMatch Best, List<Group> Groups)>();
			for (int file = 0; file < files; file++) {
				if (groupOf[file] is not { Files.Count: 1 })
					continue;
				List<FileMatch> own = matches.SelectMany(m => m.Of(file)).Order().ToList();
				leftOvers.Add((file, own[0], own.Select(m => groupOf[m.Other]!).Where(g => g.Files.Count > 1).Distinct()
					.OrderByDescending(g => Sample(g.Files).Average(other => alike(file, other) ? 1d : 0d)).ToList()));
			}
			int joined = 0;
			foreach (var (file, _, groups) in leftOvers.OrderBy(f => f.Best)) {
				if (groups.Find(g => g.LeftOvers * 2 < g.Files.Count && mayJoin(file, Sample(g.Files))) is not { } group)
					continue;
				group.Files.Add(file);
				group.LeftOvers++;
				groupOf[file] = group;
				joined++;
			}
			return (joined, leftOvers.Count - joined);
		}

		/// <summary>In larger groups, <see cref="FindOutliers"/> does not compare all files with each other.</summary>
		internal const int MaxCompared = 1000;

		/// <summary>
		/// The files of a group that match only some of the others, and which ones they match. As few as possible: of
		/// two files that differ, only the one that differs from more files is an outlier. So the others all match.
		/// </summary>
		/// <param name="main">Rather not an outlier.</param>
		/// <param name="match">Whether two files match.</param>
		/// <param name="bestMatches">Some of the matches of a file. They have to do in a larger group.</param>
		public static Dictionary<int, int[]> FindOutliers(IReadOnlyList<int> group, int main, Func<int, int, bool> match, Func<int, IEnumerable<int>> bestMatches) {
			IReadOnlyList<int> compared = Sample(group, MaxCompared);
			var differing = new Dictionary<int, HashSet<int>>();
			void AddDiffering(int file, int other) {
				if (!differing.TryGetValue(file, out HashSet<int>? others))
					differing[file] = others = new();
				others.Add(other);
			}
			for (int i = 1; i < compared.Count; i++)
				for (int j = 0; j < i; j++)
					if (!match(compared[i], compared[j])) {
						AddDiffering(compared[i], compared[j]);
						AddDiffering(compared[j], compared[i]);
					}

			var outliers = new HashSet<int>();
			Dictionary<int, int> remaining = differing.ToDictionary(d => d.Key, d => d.Value.Count);
			while (remaining.Count > 0 && remaining.MaxBy(r => (r.Value, r.Key != main, r.Key)) is { Value: > 0, Key: var worst }) {
				outliers.Add(worst);
				remaining.Remove(worst);
				foreach (int other in differing[worst])
					if (remaining.ContainsKey(other))
						remaining[other]--;
			}
			if (compared.Count == group.Count)
				return outliers.ToDictionary(file => file, file => group.Where(other => other != file && !differing[file].Contains(other)).ToArray());

			IReadOnlyList<int> alike = Sample(compared.Where(file => !outliers.Contains(file)).ToList());
			outliers.UnionWith(group.Except(compared).Where(file => alike.Any(other => !match(file, other))));
			var members = group.ToHashSet();
			return outliers.ToDictionary(file => file, file => bestMatches(file).Where(members.Contains).Distinct().Order().ToArray());
		}

		/// <summary>
		/// Of two files that differ, a third one can be a copy of only one. When it is this many times closer to one of
		/// them, its match with the other one does not count: a new copy of A also resembles B, but does not bring it back.
		/// </summary>
		const float ClearlyCloser = 2;

		/// <summary>
		/// What there is to show of a group in which the user has marked files as "not a match": those that have a match
		/// in it about which nothing was said yet. This can be nothing at all, or several groups.
		/// <para>
		/// The groups themselves are made as if there were no marks. Otherwise each mark would bring up the next best
		/// matches of its files, and with many similar pictures it takes 13 scans instead of 2 to get through them.
		/// </para>
		/// </summary>
		/// <param name="differ">Whether the user said that two files differ.</param>
		public static List<int[]> GetUnmarked(int[] group, FileMatches[] matches, Func<int, int, bool> differ) {
			var members = group.ToHashSet();
			Dictionary<int, List<FileMatch>> unmarked = group.ToDictionary(file => file, file =>
				matches.SelectMany(m => m.Of(file)).Where(match => members.Contains(match.Other) && !differ(file, match.Other)).Order().ToList());

			bool IsCopyOfAnother(int file, int other, FileMatch match) => unmarked[file]
				.Where(better => better.Flags.HasFlag(DuplicateFlags.AiMatched) == match.Flags.HasFlag(DuplicateFlags.AiMatched)) // else, they are measured in different ways
				.TakeWhile(better => better.Difference * ClearlyCloser < match.Difference)
				.Any(better => differ(better.Other, other));

			var connected = group.ToDictionary(file => file, _ => new List<int>());
			foreach (int file in group)
				foreach (FileMatch match in unmarked[file])
					if (!IsCopyOfAnother(file, match.Other, match) && !IsCopyOfAnother(match.Other, file, match)) {
						connected[file].Add(match.Other);
						connected[match.Other].Add(file);
					}

			var parts = new List<int[]>();
			foreach (int first in group) {
				if (!members.Remove(first))
					continue; // in one of the parts already
				var part = new List<int> { first };
				for (int i = 0; i < part.Count; i++)
					part.AddRange(connected[part[i]].Where(members.Remove));
				if (part.Count > 1)
					parts.Add(part.Order().ToArray());
			}
			return parts;
		}
	}
}
