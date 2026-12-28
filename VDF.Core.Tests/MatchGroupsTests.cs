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

using VDF.Core.Utils;

namespace VDF.Core.Tests;

/// <summary>
/// The groups were built while the matches came in, so they depended on which thread was first: the same files gave
/// other groups in every scan, and when A matches B and B matches C, but A does not match C, one of them was missing.
/// </summary>
public class MatchGroupsTests {

	/// <summary>The matches of a comparison, in the order in which they are found.</summary>
	static FileMatches Found(int files, IEnumerable<(int A, int B, float Difference)> matches) {
		var found = new FileMatches(files);
		foreach (var (a, b, difference) in matches)
			found.Add(a, b, difference, DuplicateFlags.None);
		return found;
	}

	static (string Groups, int Joined, int Missing) Group(int files, params (int A, int B, float Difference)[] matches) {
		var pairs = matches.Select(m => (Math.Min(m.A, m.B), Math.Max(m.A, m.B))).ToHashSet();
		var found = Found(files, matches);
		var groups = new MatchGroups(files, (a, b) => pairs.Contains((Math.Min(a, b), Math.Max(a, b))));
		groups.Join(found.InOrder(), requiredShare: 1);
		var (joined, missing) = groups.AddLeftOvers([found], (_, _) => true);
		return (Text(groups), joined, missing);
	}

	static string Text(MatchGroups groups) => string.Join(" | ", groups.ToList().Select(g => string.Join(" ", g)));

	[Fact]
	public void FilesThatAllMatch_AreOneGroup() {
		Assert.Equal(("0 1 3 | 2 4", 0, 0), Group(6, (0, 1, .1f), (1, 3, .2f), (0, 3, .3f), (2, 4, .1f)));
	}

	/// <summary>The middle one of three belongs to its better match. The other one is not left out.</summary>
	[Fact]
	public void FileThatMatchesOneOfAPair_JoinsThem() {
		Assert.Equal(("0 1 2", 1, 0), Group(3, (0, 1, .1f), (1, 2, .2f)));
	}

	/// <summary>A chain falls apart where its files are least alike.</summary>
	[Fact]
	public void Chain_BecomesPairsOfTheBestMatches() {
		Assert.Equal(("0 1 | 2 3 | 4 5", 0, 0), Group(6, (0, 1, .1f), (1, 2, .3f), (2, 3, .1f), (3, 4, .3f), (4, 5, .1f)));
	}

	/// <summary>A nearly empty picture can match many others that have nothing in common.</summary>
	[Fact]
	public void FileThatMatchesManyDifferentOnes_CollectsOnlyAFew() {
		var matches = Enumerable.Range(1, 10).Select(i => (0, i, (11 - i) / 100f)).ToArray();

		Assert.Equal(("0 8 9 10", 2, 7), Group(11, matches)); // the best ones
	}

	[Fact]
	public void LeftOver_JoinsTheGroupWithTheMostInCommon() {
		// 6 is most like 0, but it matches two of the other three.
		(int, int, float)[] groups = [(0, 1, .01f), (0, 2, .01f), (1, 2, .01f), (3, 4, .01f), (3, 5, .01f), (4, 5, .01f)];

		Assert.Equal(("0 1 2 | 3 4 5 6", 1, 0), Group(7, [.. groups, (0, 6, .02f), (3, 6, .04f), (4, 6, .04f)]));
		Assert.Equal(("0 1 2 | 3 4 5 6", 1, 0), Group(7, [.. groups, (0, 6, .04f), (3, 6, .02f)])); // or the better match
	}

	[Fact]
	public void LeftOver_JoinsAnotherGroup_WhenItMayNotJoinTheFirst() {
		var found = Found(5, [(0, 1, .01f), (2, 3, .01f), (0, 4, .02f), (2, 4, .03f)]);
		string Groups(Func<int, IReadOnlyList<int>, bool> mayJoin, int expectedMissing) {
			var alike = new HashSet<(int, int)> { (0, 1), (2, 3), (0, 4), (2, 4) };
			var groups = new MatchGroups(5, (a, b) => alike.Contains((Math.Min(a, b), Math.Max(a, b))));
			groups.Join(found.InOrder(), requiredShare: 1);
			Assert.Equal((1 - expectedMissing, expectedMissing), groups.AddLeftOvers([found], mayJoin));
			return Text(groups);
		}

		Assert.Equal("0 1 4 | 2 3", Groups((_, _) => true, 0));
		Assert.Equal("0 1 | 2 3 4", Groups((file, group) => file == 4 && !group.Contains(0), 0));
		Assert.Equal("0 1 | 2 3", Groups((_, _) => false, 1));
	}

	/// <summary>
	/// Compared with the plain rule: two groups are joined when all of their files match. Remembering the ones that
	/// do not fit together must not change that, nor may the order in which the matches are found.
	/// </summary>
	[Theory]
	[InlineData(1, 40, 0.1)]
	[InlineData(2, 40, 0.3)]
	[InlineData(3, 30, 0.6)]
	[InlineData(4, 60, 0.8)]
	public void AnyOrder_GivesTheSameGroups(int seed, int files, double density) {
		var random = new Random(seed);
		var matches = (from a in Enumerable.Range(0, files) from b in Enumerable.Range(a + 1, files - a - 1)
					   where a / 10 == b / 10 ? random.NextDouble() < density : random.NextDouble() < density / 10
					   select (A: a, B: b, Difference: random.Next(5) / 100f)).ToArray(); // many ties
		var pairs = matches.Select(m => (m.A, m.B)).ToHashSet();
		bool Alike(int a, int b) => pairs.Contains((Math.Min(a, b), Math.Max(a, b)));

		var expected = Enumerable.Range(0, files).Select(file => new List<int> { file }).ToList();
		foreach (var (a, b, _) in matches.OrderBy(m => m.Difference).ThenBy(m => m.B).ThenBy(m => m.A)) {
			List<int> groupA = expected.Single(g => g.Contains(a)), groupB = expected.Single(g => g.Contains(b));
			if (groupA != groupB && groupA.All(x => groupB.All(y => Alike(x, y)))) {
				groupA.AddRange(groupB);
				expected.Remove(groupB);
			}
		}

		var results = new HashSet<string>();
		for (int run = 0; run < 20; run++) {
			random.Shuffle(matches);
			var found = Found(files, matches);
			var groups = new MatchGroups(files, Alike);
			groups.Join(found.InOrder(), requiredShare: 1);
			Assert.Equal(expected.Where(g => g.Count > 1).Select(g => string.Join(" ", g.Order())).Order(), groups.ToList().Select(g => string.Join(" ", g)).Order());

			var (joined, missing) = groups.AddLeftOvers([found], (_, _) => true);
			int[] withAMatch = matches.SelectMany(m => new[] { m.A, m.B }).Distinct().ToArray(), inGroups = groups.ToList().SelectMany(g => g).ToArray();
			Assert.Equal(withAMatch.Length - missing, inGroups.Length);
			Assert.Equal(inGroups.Length, inGroups.Distinct().Count());
			Assert.Equal(joined + missing, expected.Count(g => g.Count == 1 && withAMatch.Contains(g[0])));
			results.Add(Text(groups));
		}
		Assert.Single(results);
	}

	/// <summary>
	/// Videos on both sides of a full second: only some of the pairs can be compared at the same moments. That the two
	/// groups did not fit together by the stricter rule before does not matter.
	/// </summary>
	[Fact]
	public void LowerShare_JoinsGroupsWithSomeDifferentFiles() {
		var alike = new HashSet<(int, int)> { (0, 1), (2, 3), (4, 5), (6, 7), (0, 2), (1, 3), (4, 6) };
		var matches = Found(8, [(0, 1, .01f), (2, 3, .01f), (4, 5, .01f), (6, 7, .01f), (0, 2, .02f), (4, 6, .02f)]).InOrder();
		var groups = new MatchGroups(8, (a, b) => alike.Contains((Math.Min(a, b), Math.Max(a, b))));

		groups.Join(matches, requiredShare: 1);
		Assert.Equal("0 1 | 2 3 | 4 5 | 6 7", Text(groups));

		groups.Join(matches, requiredShare: 0.5); // two of four pairs, and one of four
		Assert.Equal("0 1 2 3 | 4 5 | 6 7", Text(groups));
	}

	static string Outliers(int files, int main, params (int A, int B)[] differing) =>
		string.Join(" | ", MatchGroups.FindOutliers(Enumerable.Range(0, files).ToArray(), main,
			(a, b) => !differing.Contains((Math.Min(a, b), Math.Max(a, b))), _ => throw new InvalidOperationException()).OrderBy(o => o.Key).Select(o => $"{o.Key}: {string.Join(" ", o.Value)}"));

	[Fact]
	public void Outliers_AreTheFewestFilesThatDiffer() {
		Assert.Equal("", Outliers(4, 0));
		Assert.Equal("1: 3", Outliers(5, 0, (0, 1), (1, 2), (1, 4))); // not the three others
		Assert.Equal("1: 3 | 4: 0 2", Outliers(5, 0, (0, 1), (1, 2), (1, 4), (3, 4)));
		// One of two files has to be it, but not the main file.
		Assert.Equal("2: 1", Outliers(3, 0, (0, 2)));
		Assert.Equal("0: 1", Outliers(3, 2, (0, 2)));
		Assert.Equal($"2: 0 {string.Join(" ", Enumerable.Range(3, MatchGroups.MaxCompared - 3))}", Outliers(MatchGroups.MaxCompared, 0, (1, 2)));
	}

	/// <summary>Too many files to compare them all with each other, for example of a camera that takes a picture every minute.</summary>
	[Fact]
	public void LargeGroup_KnowsTheBestMatchesOfItsOutliers() {
		const int Files = 5000;
		int compared = 0;
		bool IsOutlier(int file) => file % 100 == 7;

		var outliers = MatchGroups.FindOutliers(Enumerable.Range(0, Files).ToArray(), 0, (a, b) => {
			compared++;
			return !IsOutlier(a) && !IsOutlier(b) || Math.Abs(a - b) < 10;
		}, file => [file + 2, file - 1, Files + file, file + 2]);

		Assert.Equal(Enumerable.Range(0, Files).Where(IsOutlier), outliers.Keys.Order());
		Assert.All(outliers, o => Assert.Equal([o.Key - 1, o.Key + 2], o.Value)); // only files of the group, each one once
		Assert.InRange(compared, 0, 700_000);
	}

	/// <summary>What is shown of a group when the user said that A and B differ.</summary>
	/// <param name="files">A letter for each number.</param>
	static string Unmarked(string files, params FileMatches[] matches) =>
		string.Join(" | ", MatchGroups.GetUnmarked(Enumerable.Range(0, files.Length).ToArray(), matches, (x, y) => "AB".Contains(files[x]) && "AB".Contains(files[y]))
			.Select(g => string.Concat(g.Select(file => files[file]).Order())));

	[Theory]
	[InlineData(.0f, .1f, "AN")]
	[InlineData(.049f, .1f, "AN")]
	[InlineData(.05f, .1f, "ABN")] // not close enough to tell whose copy it is
	[InlineData(.1f, .1f, "ABN")]
	[InlineData(.1f, .04f, "BN")]
	public void NewFile_LeavesTheGroupOfTheOneThatItIsNotACopyOf(float differenceToA, float differenceToB, string expected) {
		foreach (string files in new[] { "ABN", "ANB", "NAB" }) {
			int a = files.IndexOf('A'), b = files.IndexOf('B'), n = files.IndexOf('N');

			Assert.Equal(expected, Unmarked(files, Found(3, [(a, b, .02f), (a, n, differenceToA), (b, n, differenceToB)])));
			// Also when only the comparison across a full second found one of the matches.
			Assert.Equal(expected, Unmarked(files, Found(3, [(a, b, .02f), (a, n, differenceToA)]), Found(3, [(b, n, differenceToB)])));
		}
	}

	[Fact]
	public void MatchesOfTheAI_AreNotComparedWithTheOthers() {
		var found = Found(3, [(0, 2, .01f)]);
		found.Add(1, 2, .2f, DuplicateFlags.AiMatched);
		Assert.Equal("ABN", Unmarked("ABN", found));

		found = new FileMatches(3);
		found.Add(0, 2, .01f, DuplicateFlags.AiMatched);
		found.Add(1, 2, .2f, DuplicateFlags.AiMatched);
		Assert.Equal("AN", Unmarked("ABN", found));
	}

	[Fact]
	public void MarkedGroup_IsShownInParts_WhenTheNewFilesHaveNothingInCommon() {
		Assert.Equal("", Unmarked("AB", Found(2, [(0, 1, .01f)])));
		Assert.Equal("ACE | BD", Unmarked("ABCDE", Found(5, [(0, 1, .01f), (0, 2, .01f), (1, 3, .01f), (2, 4, .02f)])));
	}

	/// <summary>
	/// 46,000 similar pictures took too much memory once (#901), and with every pair kept, 100,000 of them still would.
	/// </summary>
	[Fact]
	public void ManySimilarFiles_AreOneGroup_WithoutComparingAllOfThem() {
		const int files = 50_000;
		var found = new FileMatches(files);
		Parallel.For(0, files, a => {
			for (int b = a + 1; b < Math.Min(a + 5, files); b++)
				found.Add(a, b, 0f, DuplicateFlags.None);
		});
		long asked = 0;
		var groups = new MatchGroups(files, (_, _) => { asked++; return true; });

		groups.Join(found.InOrder(), requiredShare: 1);

		Assert.Equal(files, Assert.Single(groups.ToList()).Length);
		Assert.True(asked < files * 100L, $"{asked:N0} pairs compared");
	}

	/// <summary>
	/// There can be a thousand matches between two groups of pictures that differ a little. One of them becomes a part
	/// of a larger group before all of these matches are looked at.
	/// </summary>
	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	public void GroupsThatDoNotFit_AreComparedOnce(int growing) {
		static int GroupOf(int file) => Math.Min(file / 30, 2); // of 30, 30 and 40 files
		bool Alike(int a, int b) => (GroupOf(a) == GroupOf(b) || GroupOf(a) == growing || GroupOf(b) == growing) && (a, b) is not ((29, 59) or (59, 29));
		var matches = (from a in Enumerable.Range(0, 100) from b in Enumerable.Range(a + 1, 99 - a) where Alike(a, b)
					   select (a, b, GroupOf(a) == GroupOf(b) ? .01f : GroupOf(b) == 2 ? .03f : a % 2 == 0 ? .02f : .04f)).ToArray();
		var inOrder = Found(100, matches).InOrder();
		int asked = 0;
		var groups = new MatchGroups(100, (a, b) => { asked++; return Alike(a, b); });
		groups.Join(inOrder.Where(m => m.Match.Difference < .02f), requiredShare: 1);
		Assert.Equal(3, groups.ToList().Count);
		asked = 0;

		groups.Join(inOrder, requiredShare: 1);

		Assert.Equal([30, 70], groups.ToList().Select(g => g.Length).Order());
		Assert.InRange(asked, 1, 30 * 30 + 30 * MatchGroups.SampleSize);
	}

	[Fact]
	public void BestMatchesOfAFile_AreKept_InAnyOrder() {
		const int others = 1000;
		(int Other, float Difference)[] all = Enumerable.Range(1, others).Select(i => (i, i % 100 / 1000f)).ToArray(); // ten of each
		FileMatch[] best = all.Select(m => new FileMatch(m.Other, m.Difference, DuplicateFlags.None)).OrderBy(m => m.Difference).ThenBy(m => m.Other).Take(FileMatches.KeptPerFile).ToArray();
		for (int run = 0; run < 20; run++) {
			new Random(run).Shuffle(all);
			var matches = new FileMatches(others + 1);

			Parallel.ForEach(all, m => matches.Add(0, m.Other, m.Difference, DuplicateFlags.None));

			Assert.Equal(best, matches.Of(0));
			// The others have no better match, so none of the thousand is lost.
			Assert.Equal(all.OrderBy(m => m.Difference).ThenBy(m => m.Other).Select(m => (0, new FileMatch(m.Other, m.Difference, DuplicateFlags.None))), matches.InOrder());
		}
	}

	/// <summary>What only the AI finds has a difference of another kind, and the pictures are less alike.</summary>
	[Fact]
	public void MatchesByTheAiOnly_ComeLast() {
		var matches = new FileMatches(4);
		matches.Add(0, 1, .01f, DuplicateFlags.AiMatched);
		matches.Add(0, 2, .07f, DuplicateFlags.Flipped);
		matches.Add(0, 3, .05f, DuplicateFlags.None);

		Assert.Equal([3, 2, 1], matches.Of(0).Select(m => m.Other));
		Assert.Equal([3, 2, 1], matches.InOrder().Select(m => m.Match.Other));
	}
}
