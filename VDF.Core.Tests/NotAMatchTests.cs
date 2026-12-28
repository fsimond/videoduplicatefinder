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

using System.Globalization;
using VDF.Core.Utils;

namespace VDF.Core.Tests;

/// <summary>
/// The user marks a group as "not a match" when its files differ. When another file joined the group later, the mark
/// had no effect any more: all files came back, and a command that keeps one of them checked the others for deletion.
/// </summary>
[Collection("DatabaseUtils")] // ScanForDuplicates reads the shared static database
public sealed class NotAMatchTests : IDisposable {

	readonly string dir = Path.Join(Path.GetTempPath(), "vdf-marks-" + Guid.NewGuid().ToString("N"));

	public void Dispose() => DatabaseUtils.Database.Clear();

	string PathOf(string name) => Path.Join(dir, name + ".jpg");

	/// <summary>Noise of the same seed, brightened by some levels: up to 12 levels apart, two pictures match.</summary>
	void Add(string name, int level, int seed = 1) {
		var frame = new byte[GrayBytesUtils.GrayByteValueLength];
		new Random(seed).NextBytes(frame);
		for (int i = 0; i < frame.Length; i++)
			frame[i] = (byte)(frame[i] / 2 + 32 + level);
		var entry = new FileEntry {
			_Path = PathOf(name), Folder = dir, invalid = false, IsImage = true, mediaInfo = new MediaInfo(),
			FileSize = 1000 + DatabaseUtils.Database.Count, // distinct sizes: never treated as hard links
		};
		entry.grayBytes[0] = frame;
		DatabaseUtils.Database.Add(entry);
	}

	ScanEngine Scan(int threads, params string[] marks) {
		var engine = new ScanEngine { NotAMatch = new NotAMatchMarks(marks.Select(m => m.Split(' ').Select(PathOf).ToHashSet(PathComparer.ForCurrentPlatform)).ToList()) };
		engine.Settings.IncludeImages = true;
		engine.Settings.ThumbnailCount = 1;
		engine.positionList.Add(0.5f);
		engine.Settings.Percent = 95f;
		engine.Settings.MatchingMaxDegreeOfParallelism = threads;
		engine.ElapsedTimer.Start();
		engine.ScanForDuplicates();
		return engine;
	}

	static string Groups(ScanEngine engine, bool withSimilarity = false) => string.Join(" | ", engine.Duplicates.GroupBy(d => d.GroupId).Select(g =>
		string.Join(" ", g.Select(d => Path.GetFileNameWithoutExtension(d.Path) + (withSimilarity ? string.Create(CultureInfo.InvariantCulture, $" {d.Similarity:0.0}") : "")).Order())).Order());

	/// <summary>Of two files that differ, the new one can be a copy of only one. The other one only comes back when that is not clear.</summary>
	[Theory]
	[InlineData(0, "a new")]
	[InlineData(3, "a new")] // 3 levels from a, 7 from b
	[InlineData(4, "a b new")]
	[InlineData(6, "a b new")]
	[InlineData(7, "b new")]
	[InlineData(12, "b new")]
	public void NewFile_IsShownWithTheOneItResembles(int level, string expected) {
		Add("a", 0);
		Add("b", 10);
		Assert.Equal("a b", Groups(Scan(1)));
		Assert.Equal("", Groups(Scan(1, "a b")));

		Add("new", level);

		Assert.Equal("a b new", Groups(Scan(1)));
		Assert.Equal(expected, Groups(Scan(1, "a b")));
		Assert.Equal("", Groups(Scan(1, "a b", "a b new")));
	}

	[Fact]
	public void SeveralMarks_CountTogether() {
		foreach (var (name, level) in new[] { ("a", 0), ("b", 4), ("c", 8) })
			Add(name, level);

		Assert.Equal("", Groups(Scan(1, "a b c deleted")));
		Assert.Equal("", Groups(Scan(1, "a b", "b c", "a c")));
		Assert.Equal("a c", Groups(Scan(1, "a b", "b c"))); // nothing was said about these two
		Assert.Equal("a b c", Groups(Scan(1, "a other", "b something", "c else")));
	}

	[Fact]
	public void MarkedFiles_AreShownApart_WhenEachHasAnotherMatch() {
		foreach (var (name, level) in new[] { ("a", 0), ("b", 2), ("like-a", -1), ("like-b", 14) })
			Add(name, level);
		Assert.Equal("a b like-a like-b", Groups(Scan(1))); // the last one only matches b

		Assert.Equal("a like-a | b like-b", Groups(Scan(1, "a b")));
	}

	/// <summary>The one that has most in common with the others was a file that the user said is different.</summary>
	[Fact]
	public void Similarity_IsNotTheOneToAFileThatDiffers() {
		foreach (var (name, level) in new[] { ("a", 0), ("b", 4), ("new", 8) })
			Add(name, level);

		Assert.Equal("a 98.4 b 98.4 new 98.4", Groups(Scan(1), withSimilarity: true));
		Assert.Equal("a 96.9 b 98.4 new 98.4", Groups(Scan(1, "a b"), withSimilarity: true));

		// A mark together with a file that is not shown makes no difference: a is in the middle of the others.
		Dispose();
		foreach (var (name, level) in new[] { ("a", 0), ("b", 8), ("new", -1), ("new2", 1) })
			Add(name, level);
		Assert.Equal("a 99.6 new 99.6 new2 99.6", Groups(Scan(1, "a b"), withSimilarity: true));
	}

	/// <summary>What the marks do not concern stays as it is, and the same files and marks give the same groups in every scan.</summary>
	[Fact]
	public void LargeLibrary_OnlyMissesWhatIsMarked() {
		var random = new Random(1);
		var files = new List<(string Name, int Level, int Seed)>();
		for (int seed = 0; seed < 300; seed++)
			for (int copies = random.Next(1, 8); copies > 0; copies--)
				files.Add((random.NextInt64().ToString("x16"), random.Next(25), seed));
		foreach (var (name, level, seed) in files)
			Add(name, level, seed);

		string[][] before = Groups(Scan(1)).Split(" | ").Select(g => g.Split(' ')).ToArray();
		string[] marks = before.Where(g => g.Length > 2).Select(g => { random.Shuffle(g); return string.Join(' ', g.Take(random.Next(2, g.Length + 1))); }).ToArray();
		Assert.True(marks.Length > 100);

		var results = new HashSet<string>();
		foreach (int threads in new[] { 1, 0, 0 }) {
			(string Name, int Level, int Seed)[] order = files.ToArray();
			random.Shuffle(order);
			Dispose();
			foreach (var (name, level, seed) in order)
				Add(name, level, seed);
			results.Add(Groups(Scan(threads, marks)));
		}
		string[][] after = Assert.Single(results).Split(" | ").Select(g => g.Split(' ')).ToArray();

		HashSet<string> markedFiles = marks.SelectMany(m => m.Split(' ')).ToHashSet(), shown = after.SelectMany(g => g).ToHashSet();
		Assert.Equal(shown.Count, after.Sum(g => g.Length));
		Assert.DoesNotContain(before.SelectMany(g => g), file => !markedFiles.Contains(file) && !shown.Contains(file));
		Assert.All(after, group => {
			Assert.Contains(before, g => group.All(g.Contains)); // a part of a group, or all of it
			Assert.DoesNotContain(marks, m => group.All(m.Split(' ').Contains));
		});
		Assert.InRange(markedFiles.Count(shown.Contains), 50, markedFiles.Count - 200); // some have a new match, others do not
	}
}
