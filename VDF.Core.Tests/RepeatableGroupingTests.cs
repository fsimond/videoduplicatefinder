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
/// The same files give the same results in every scan, whatever the order in the database and the number of threads,
/// and a file that matches another one is not missing from them.
/// </summary>
[Collection("DatabaseUtils")] // ScanForDuplicates reads the shared static database
public sealed class RepeatableGroupingTests : IDisposable {

	readonly string dir = Path.Join(Path.GetTempPath(), "vdf-grouping-" + Guid.NewGuid().ToString("N"));
	long nextSize = 1000;

	public void Dispose() => DatabaseUtils.Database.Clear(); // the next entries keep the order in which they are added

	/// <summary>
	/// Noise, so pictures of different seeds have nothing in common. The levels brighten its quarters:
	/// a picture that is 12 levels brighter on average still matches, one that is 13 levels brighter does not.
	/// </summary>
	static byte[] Picture(int seed, params int[] levels) {
		var frame = new byte[GrayBytesUtils.GrayByteValueLength];
		new Random(seed).NextBytes(frame);
		for (int i = 0; i < frame.Length; i++)
			frame[i] = (byte)(frame[i] / 2 + 32 + levels[i * levels.Length / frame.Length]);
		return frame;
	}

	FileEntry Add(string name, byte[] frame, bool isImage = false, int seconds = 100) {
		var entry = new FileEntry {
			_Path = Path.Join(dir, name + (isImage ? ".jpg" : ".mp4")),
			Folder = dir,
			FileSize = nextSize++, // distinct sizes: never treated as hard links
			invalid = false,
			IsImage = isImage,
			mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(isImage ? 0 : seconds) },
		};
		entry.grayBytes[isImage ? 0 : entry.GetGrayBytesIndex(0.5f)] = frame;
		DatabaseUtils.Database.Add(entry);
		return entry;
	}

	static ScanEngine NewEngine() {
		var engine = new ScanEngine();
		engine.Settings.ThumbnailCount = 1;
		engine.positionList.Add(0.5f);
		engine.Settings.Percent = 95f;
		engine.Settings.IncludeImages = true;
		engine.ElapsedTimer.Start();
		return engine;
	}

	/// <summary>The groups as they are listed, with the similarity and the marks of each file.</summary>
	static string Results(ScanEngine engine) {
		engine.ScanForDuplicates();
		return string.Join(" | ", engine.Duplicates.GroupBy(d => d.GroupId).Select(g => string.Join(", ", g.Select(d =>
			string.Create(CultureInfo.InvariantCulture, $"{Path.GetFileNameWithoutExtension(d.Path)} {d.Similarity:0.0}{(d.Flags == DuplicateFlags.None ? "" : " " + d.Flags)}")))));
	}

	/// <summary>Each file only matches its neighbors. One of three such files was missing, a random one of them.</summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void FilesThatMatchInAChain_AreAllListed_InAnyOrder(bool images) {
		var engine = NewEngine();
		foreach (int[] order in Orders(5)) {
			foreach (int i in order)
				Add("abcde"[i].ToString(), Picture(1, 10 * i), images);

			Assert.Equal("a 96.1, b 96.1 | c 96.1, d 96.1, e 96.1", Results(engine));
			Dispose();
		}
	}

	static IEnumerable<int[]> Orders(int count) => count == 0 ? [[]] :
		Orders(count - 1).SelectMany(order => Enumerable.Range(0, count).Select(at => order.Take(at).Append(count - 1).Concat(order.Skip(at)).ToArray()));

	/// <summary>Matches of all kinds, found by many threads; in the first library by comparing similar lengths only.</summary>
	[Theory]
	[InlineData(ScanEngine.BucketActivationThreshold, false, false, false)]
	[InlineData(1000, true, false, false)]
	[InlineData(1000, false, true, false)]
	[InlineData(1000, false, false, true)]
	public void LargeLibrary_GivesTheSameResultsInEveryScan(int minFiles, bool images, bool usePHashing, bool combined) {
		var random = new Random(1);
		var files = new List<(string Name, byte[] Frame, int Seconds)>();
		for (int video = 0; files.Count < minFiles; video++)
			for (int copies = random.Next(1, 7), seconds = random.Next(60, 90); copies > 0; copies--) {
				byte[] frame = Picture(video, random.Next(20), random.Next(20), random.Next(20), random.Next(20));
				files.Add((random.NextInt64().ToString("x16"), random.Next(3) == 0 ? GrayBytesUtils.FlipGrayScale(frame) : frame, seconds + random.Next(3)));
			}
		var engine = NewEngine();
		engine.Settings.CompareHorizontallyFlipped = true;
		(engine.Settings.UsePHashing, engine.Settings.CombineGrayscaleAndPHash) = (usePHashing, combined);

		var results = new HashSet<string>();
		foreach (int threads in new[] { 1, 0, 0, 0 }) {
			engine.Settings.MatchingMaxDegreeOfParallelism = threads;
			(string Name, byte[] Frame, int Seconds)[] order = files.ToArray();
			random.Shuffle(order);
			Dispose();
			foreach (var (name, frame, seconds) in order)
				Add(name, frame, images, seconds);
			results.Add(Results(engine));
		}

		Assert.Single(results);
		Assert.Equal(engine.Duplicates.Select(d => d.Path).Order(), FilesWithAMatch(engine).Order());
		Assert.InRange(engine.Duplicates.Count, files.Count / 2, files.Count - 10);
	}

	static IEnumerable<string> FilesWithAMatch(ScanEngine engine) {
		FileEntry[] files = DatabaseUtils.Database.ToArray();
		bool usePHashing = engine.Settings.UsePHashing || engine.Settings.CombineGrayscaleAndPHash;
		foreach (FileEntry file in files)
			Assert.True(engine.TryBuildCompareSnapshot(file, usePHashing));
		return from a in files
			   where files.Any(b => a != b && Math.Abs(a.mediaInfo!.Duration.TotalSeconds - b.mediaInfo!.Duration.TotalSeconds) < 10 && engine.IsDuplicateForGrouping(a, b))
			   select a.Path;
	}

	/// <summary>
	/// The command line and the web app can clean up the groups in which all files have 100 %. When two pairs of
	/// identical files were found first and joined later, all four had that, and one of two different videos was gone.
	/// </summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void TwoPairsOfIdenticalFiles_AreNotAllTheSame(bool images) {
		const int groups = 300;
		var files = (from i in Enumerable.Range(0, groups) from file in new[] { ("a", 0), ("a2", 0), ("b", 8), ("b2", 8) } select (Seed: i, Name: file.Item1, Level: file.Item2)).ToArray();
		new Random(1).Shuffle(files);
		foreach (var (seed, name, level) in files)
			Add($"{seed:000}{name}", Picture(seed, level), images);

		Assert.Equal(string.Join(" | ", Enumerable.Range(0, groups).Select(i => $"{i:000}a 100.0, {i:000}a2 100.0, {i:000}b 96.9, {i:000}b2 96.9")), Results(NewEngine()));
	}

	/// <summary>The same with more files than matches are kept for each.</summary>
	[Fact]
	public void ManySimilarFiles_ShowTheirSimilarityToTheSameFile() {
		for (int i = 0; i < 5 * FileMatches.KeptPerFile; i++)
			Add($"{i:000}", Picture(1, i / FileMatches.KeptPerFile), isImage: true);
		var engine = NewEngine();

		engine.ScanForDuplicates();

		Assert.Single(engine.Duplicates.Select(d => d.GroupId).Distinct());
		Assert.Equal([(99.2f, 128), (99.6f, 128), (100f, 64)], engine.Duplicates.GroupBy(d => MathF.Round(d.Similarity, 1)).Select(g => (g.Key, g.Count())).Order());
	}

	/// <summary>The file in the middle, not the first or the last one.</summary>
	[Fact]
	public void MainFile_IsTheOneThatTheOthersResembleMost() {
		foreach (var (name, level) in new[] { ("a", 12), ("b", 0), ("c", 7) })
			Add(name, Picture(1, level));

		Assert.Equal("a 98.0, b 97.3, c 98.0", Results(NewEngine()));
	}

	/// <summary>"main" matches the most files. "far" does not match it, only "a".</summary>
	[Fact]
	public void FileThatDoesNotMatchTheMainFile_ShowsItsBestMatch() {
		Add("main", Picture(1, 0));
		Add("b", Picture(1, 4));
		Add("a", Picture(1, 8));
		Add("c1", Picture(1, 48, 0, 0, 0));
		Add("c2", Picture(1, 0, 48, 0, 0));
		Add("far", Picture(1, 8, 8, 8, 48));

		Assert.Equal("a 96.9, b 98.4, c1 95.3, c2 95.3, far 96.1, main 98.4", Results(NewEngine()));
	}

	[Fact]
	public void WithoutMatches_NoOldResultsStay() {
		Add("a", Picture(1, 0));
		Add("b", Picture(1, 8));
		var engine = NewEngine();
		Assert.Equal("a 96.9, b 96.9", Results(engine));

		engine.Settings.Percent = 98f;

		Assert.Equal("", Results(engine));
	}

	/// <summary>Looking up the files of the results takes a while when they are in the network.</summary>
	[Fact]
	public void Progress_CountsTheGroups() {
		for (int i = 0; i < 20; i++)
			foreach (string name in new[] { "a", "b" })
				Add($"{i:00}{name}", Picture(i, 0));
		var engine = NewEngine();
		var steps = new List<(string Stage, int Position, int Of)>();
		engine.Progress += (_, e) => { lock (steps) steps.Add((e.CurrentStage, e.CurrentPosition, e.MaxPosition)); };

		engine.ScanForDuplicates();

		Assert.Equal(("validating duplicate groups", 20, 20), steps[^1]);
	}

	/// <summary>The marks say how a file differs from the main one, so that one has none.</summary>
	[Theory]
	[InlineData(false, "a 100.0, b 100.0, mirrored 100.0 Flipped")]
	[InlineData(true, "a 100.0, b 100.0 GrayscaleMatched, PHashMatched, mirrored 100.0 Flipped, GrayscaleMatched, PHashMatched")]
	public void MainFile_HasNoMarks(bool combined, string expected) {
		Add("mirrored", GrayBytesUtils.FlipGrayScale(Picture(1, 0)));
		Add("a", Picture(1, 0));
		Add("b", Picture(1, 0));
		var engine = NewEngine();
		engine.Settings.CompareHorizontallyFlipped = true;
		engine.Settings.CombineGrayscaleAndPHash = combined;

		Assert.Equal(expected, Results(engine));
	}
}
