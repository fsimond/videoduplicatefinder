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
using VDF.Core.ViewModels;

namespace VDF.Core.Tests;

/// <summary>
/// A matches B and B matches C, but A does not match C: all three are in one group. The commands that keep one file of
/// a group checked the others for deletion, even when none of them was a copy of the one to keep.
/// </summary>
[Collection("DatabaseUtils")] // ScanForDuplicates reads the shared static database
public sealed class OutliersOfGroupsTests : IDisposable {

	readonly string dir = Path.Join(Path.GetTempPath(), "vdf-outliers-" + Guid.NewGuid().ToString("N"));

	public void Dispose() => DatabaseUtils.Database.Clear();

	/// <summary>A group as the scan returns it: a letter for each file, and the pairs that do not match.</summary>
	static DuplicateItem[] Group(string files, params string[] differing) {
		int[] numbers = Enumerable.Range(0, files.Length).ToArray();
		var outliers = MatchGroups.FindOutliers(numbers, 0, (a, b) => !differing.Any(d => d.Contains(files[a]) && d.Contains(files[b])), _ => []);
		return numbers.Select(i => new DuplicateItem {
			Path = files[i].ToString(), Folder = "", SizeLong = 100 - i,
			NumberInGroup = outliers.Count > 0 ? i + 1 : 0,
			MatchesOnly = outliers.GetValueOrDefault(i)?.Select(other => other + 1).ToArray(),
		}).ToArray();
	}

	static string Names(IEnumerable<DuplicateItem> items) => string.Concat(items.Select(d => Path.GetFileNameWithoutExtension(d.Path)));

	/// <summary>The files to keep, the first one of the group before the others, and the ones to delete.</summary>
	static string Split(IList<DuplicateItem> items, Func<string, bool>? exists = null) {
		var (keep, delete) = QualityRanker.SplitGroup(items, d => d, candidates => candidates[0], exists ?? (_ => true));
		return $"{Names(keep)} - {Names(delete)}";
	}

	[Fact]
	public void OnlyFilesThatMatchAKeptOne_AreDeleted() {
		Assert.Equal("a - bcd", Split(Group("abcd")));
		Assert.Equal("ad - bc", Split(Group("abcd", "ad"))); // d can be another video
		Assert.Equal("ac - bd", Split(Group("abcd", "ac", "ad"))); // c and d match each other: one of them can go
		Assert.Equal("acd - b", Split(Group("abcd", "ac", "ad", "cd")));
		Assert.Equal("ab - cd", Split(Group("abcd", "ab"))); // the best file is the one that is different
		Assert.Equal("a - ", Split(Group("a")));
		Assert.Equal("aa - b", Split(Group("aab"))); // the same file twice
	}

	[Fact]
	public void FilesThatAreNotThere_DoNotCount() {
		var items = Group("abcd", "ac", "bc");
		Assert.Equal("ac - bd", Split(items));

		// a is gone, so b is kept. c does not match b either.
		Assert.Equal("bc - ad", Split(items, path => path != "a"));
		// c is gone and nothing takes its place. There is nothing to lose.
		Assert.Equal("ac - bd", Split(items, path => path != "c"));
	}

	/// <summary>Clips can be from different parts of a video. Only the video itself can take their place.</summary>
	[Fact]
	public void Clips_DoNotMatchEachOther() {
		var items = Group("abcd");
		items[2].Flags = items[3].Flags = DuplicateFlags.PartialClip | DuplicateFlags.AiMatched;

		Assert.Equal("a - bcd", Split(items));
		Assert.Empty(DuplicateItem.CountMatchesOfOutliers(items));

		Assert.Equal("cd - ", Split(items[2..])); // the user removed the video from the list
		Assert.Equal([0, 0], DuplicateItem.CountMatchesOfOutliers(items[2..]).Values);
		Assert.Empty(DuplicateItem.CountMatchesOfOutliers(items[3..]));
	}

	[Fact]
	public void CountMatchesOfOutliers_CountsWhatIsLeftOfTheGroup() {
		string Outliers(params DuplicateItem[] items) =>
			string.Join(", ", DuplicateItem.CountMatchesOfOutliers(items).Select(o => $"{o.Key.Path} {o.Value}"));
		var items = Group("abcd", "da", "db");

		Assert.Equal("d 1", Outliers(items));
		Assert.Equal("d 0", Outliers(items[0], items[1], items[3]));
		Assert.Equal("", Outliers(items[2], items[3])); // these two match
		Assert.Equal("", Outliers(Group("abcd")));
	}

	/// <summary>Results of older versions do not say which files match each other.</summary>
	[Fact]
	public void WithoutMatchData_AllFilesMatch() {
		var items = Group("abc");
		Assert.All(items, item => Assert.Equal((0, null), (item.NumberInGroup, item.MatchesOnly)));

		Assert.True(items[0].Matches(items[1]) && items[2].Matches(items[0]));
	}

	FileEntry Add(string name, int seed, bool flip, params int[] levels) {
		var frame = new byte[GrayBytesUtils.GrayByteValueLength];
		new Random(seed).NextBytes(frame);
		for (int i = 0; i < frame.Length; i++)
			frame[i] = (byte)(frame[i] / 2 + 32 + levels[i * levels.Length / frame.Length]);
		var entry = new FileEntry {
			_Path = Path.Join(dir, name + ".jpg"), Folder = dir, invalid = false, IsImage = true, mediaInfo = new MediaInfo(),
			FileSize = 1000 + DatabaseUtils.Database.Count, // distinct sizes: never treated as hard links
		};
		entry.grayBytes[0] = flip ? GrayBytesUtils.FlipGrayScale(frame) : frame;
		DatabaseUtils.Database.Add(entry);
		return entry;
	}

	static ScanEngine Scan(params string[][] marks) {
		var engine = new ScanEngine();
		if (marks.Length > 0)
			engine.NotAMatch = new NotAMatchMarks(marks.Select(m => m.ToHashSet(PathComparer.ForCurrentPlatform)).ToList());
		engine.Settings.IncludeImages = true;
		engine.Settings.ThumbnailCount = 1;
		engine.positionList.Add(0.5f);
		engine.Settings.Percent = 95f;
		engine.Settings.CompareHorizontallyFlipped = true;
		engine.ElapsedTimer.Start();
		engine.ScanForDuplicates();
		return engine;
	}

	static IEnumerable<(DuplicateItem A, DuplicateItem B)> Pairs(IEnumerable<DuplicateItem> items) => items.SelectMany(a => items.Where(b => b != a).Select(b => (a, b)));

	/// <summary>What the results say about two files of a group is what the comparison says, not what the user says.</summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void Results_KnowWhichFilesMatch(bool withMarks) {
		var random = new Random(1);
		for (int picture = 0; picture < 300; picture++)
			for (int copy = random.Next(1, 12); copy > 0; copy--)
				Add($"{picture}-{copy}", picture, random.Next(3) == 0, random.Next(32), random.Next(32), random.Next(32), random.Next(32));
		ScanEngine engine = Scan();
		string[][] marks = !withMarks ? [] : engine.Duplicates.GroupBy(d => d.GroupId).Where(g => g.Count() > 3).Select(g => g.Take(2).Select(d => d.Path).ToArray()).ToArray();
		if (withMarks)
			engine = Scan(marks);

		Dictionary<string, FileEntry> files = DatabaseUtils.Database.ToDictionary(e => e.Path);
		foreach (FileEntry file in files.Values)
			Assert.True(engine.TryBuildCompareSnapshot(file, false));
		int differing = 0, markedAndMatching = 0;
		DuplicateItem[][] groups = engine.Duplicates.GroupBy(d => d.GroupId).Select(g => g.ToArray()).ToArray();
		foreach (DuplicateItem[] group in groups) {
			foreach (var (a, b) in Pairs(group)) {
				bool expected = engine.IsDuplicateForGrouping(files[a.Path], files[b.Path]);
				Assert.Equal(expected, a.Matches(b));
				if (!expected) differing++;
				if (expected && marks.Any(m => m.Contains(a.Path) && m.Contains(b.Path))) markedAndMatching++;
			}
			// All but the outliers match each other.
			var outliers = DuplicateItem.CountMatchesOfOutliers(group);
			Assert.Equal(outliers.Count > 0, group.All(d => d.NumberInGroup > 0));
			Assert.Equal(outliers.Count > 0, group.Any(d => d.NumberInGroup > 0));
			Assert.All(outliers, o => Assert.Equal(group.Count(d => d != o.Key && d.Matches(o.Key)), o.Value));
			Assert.All(Pairs(group.Where(d => !outliers.ContainsKey(d))), p => Assert.True(p.A.Matches(p.B)));

			var (keep, delete) = QualityRanker.SplitGroup(group, d => d, candidates => candidates[random.Next(candidates.Count)], _ => true);
			Assert.Equal(group.Select(d => d.Path).Order(), keep.Concat(delete).Select(d => d.Path).Order());
			Assert.All(delete, d => Assert.Contains(keep, d.Matches));
			Assert.All(Pairs(keep), p => Assert.False(p.A.Matches(p.B)));
		}
		Assert.InRange(differing, 300, 100_000);
		Assert.InRange(groups.Count(g => g.All(d => d.NumberInGroup == 0)), 20, groups.Length - 20);
		Assert.Equal(withMarks, markedAndMatching > 20);
	}
}
