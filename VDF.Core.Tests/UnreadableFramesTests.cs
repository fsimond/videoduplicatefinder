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
/// A video that could not be read at one of the sampled moments was left out of the comparison
/// altogether: a copy that broke off at 65% was found by one sampled frame and missed by three.
/// Now it is compared by the moments both videos have.
/// </summary>
[Collection("DatabaseUtils")] // ScanForDuplicates reads the shared static database
public sealed class UnreadableFramesTests : IDisposable {

	readonly List<FileEntry> added = new();
	readonly string dir = Path.Join(Path.GetTempPath(), "vdf-unreadable-" + Guid.NewGuid().ToString("N"));
	long nextSize = 1000;

	public void Dispose() {
		DatabaseUtils.Database.Clear(); // and unlike after Remove, the next entries keep the order in which they are added
		added.Clear();
	}

	/// <summary>Noise: pictures of different seeds are far below any similarity limit.</summary>
	static byte[] Picture(int seed) {
		var frame = new byte[GrayBytesUtils.GrayByteValueLength];
		new Random(seed).NextBytes(frame);
		return frame;
	}

	static ScanEngine NewEngine(int frames = 3) {
		var engine = new ScanEngine();
		engine.Settings.ThumbnailCount = frames;
		engine.positionList.AddRange(ScanEngine.BuildSamplePositions(frames));
		engine.Settings.Percent = 95f;
		engine.ElapsedTimer.Start();
		return engine;
	}

	/// <param name="frames">One per sampled position: the seed of its picture, 0 where the video cannot be read.</param>
	FileEntry AddVideo(string name, params int[] frames) {
		var entry = new FileEntry {
			_Path = Path.Join(dir, name),
			Folder = dir,
			FileSize = nextSize++, // distinct sizes: never treated as hard links
			invalid = false,
			mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(100) },
		};
		var positions = ScanEngine.BuildSamplePositions(frames.Length);
		for (int i = 0; i < frames.Length; i++)
			entry.grayBytes[entry.GetGrayBytesIndex(positions[i])] = frames[i] == 0 ? null : Picture(frames[i]);
		DatabaseUtils.Database.Add(entry);
		added.Add(entry);
		return entry;
	}

	static bool AreDuplicates(ScanEngine engine, FileEntry a, FileEntry b, out float difference) {
		bool usePHashing = engine.Settings.UsePHashing || engine.Settings.CombineGrayscaleAndPHash;
		Assert.True(engine.TryBuildCompareSnapshot(a, usePHashing));
		Assert.True(engine.TryBuildCompareSnapshot(b, usePHashing));
		bool result = engine.CheckIfDuplicate(a, null, null, b, out difference);
		Assert.Equal(result, engine.CheckIfDuplicate(b, null, null, a, out float reversed));
		Assert.Equal(difference, reversed);
		return result;
	}

	[Theory]
	[InlineData(1, 1)]
	[InlineData(2, 1)]
	[InlineData(3, 2)]
	[InlineData(4, 2)]
	[InlineData(5, 3)]
	[InlineData(20, 10)]
	public void HalfOfTheMoments_AreEnough(int sampled, int required) => Assert.Equal(required, FileEntry.RequiredFrames(sampled));

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void IncompleteCopy_IsFound(bool usePHashing) {
		var engine = NewEngine();
		engine.Settings.UsePHashing = usePHashing;
		AddVideo("good.mp4", 1, 2, 3);
		AddVideo("cut.mp4", 1, 2, 0);
		AddVideo("start-missing.mp4", 0, 2, 3);
		AddVideo("other.mp4", 4, 5, 6);
		AddVideo("other-cut.mp4", 7, 8, 0);

		engine.ScanForDuplicates();

		Assert.Equal(["cut.mp4", "good.mp4", "start-missing.mp4"], engine.Duplicates.Select(d => Path.GetFileName(d.Path)).Order());
		Assert.Single(engine.Duplicates.Select(d => d.GroupId).Distinct());
		Assert.All(engine.Duplicates, d => Assert.Equal(100f, d.Similarity));
	}

	/// <summary>Two copies that miss different moments may have too few in common to say that they are the same.</summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void TooFewCommonMoments_AreNoMatch(bool usePHashing) {
		var engine = NewEngine();
		engine.Settings.UsePHashing = usePHashing;
		var cut = AddVideo("cut.mp4", 1, 2, 0);
		var startMissing = AddVideo("start-missing.mp4", 0, 2, 3);

		Assert.False(AreDuplicates(engine, cut, startMissing, out _));
		Assert.True(AreDuplicates(engine, cut, AddVideo("good.mp4", 1, 2, 3), out _));

		var four = NewEngine(frames: 4);
		four.Settings.UsePHashing = usePHashing;
		Assert.True(AreDuplicates(four, AddVideo("4a.mp4", 1, 2, 3, 0), AddVideo("4b.mp4", 0, 2, 3, 4), out _));
	}

	/// <summary>
	/// Two copies with too little in common to be compared stay in the group of the file they both match,
	/// whatever the order in which the files are compared.
	/// </summary>
	[Fact]
	public void CopiesDamagedInDifferentPlaces_AreInOneGroup() {
		var engine = NewEngine();
		(string Name, int[] Frames)[] videos = [
			("start-missing.mp4", [0, 2, 3]), ("cut-1.mp4", [1, 2, 0]), ("cut-2.mp4", [1, 2, 0]), ("good.mp4", [1, 2, 3]), ("cut-3.mp4", [1, 2, 0])];
		for (int first = 0; first < videos.Length; first++) {
			foreach (var video in videos.Skip(first).Concat(videos.Take(first)))
				AddVideo(video.Name, video.Frames);

			engine.ScanForDuplicates();

			Assert.Equal(videos.Length, engine.Duplicates.Count);
			Assert.Single(engine.Duplicates.Select(d => d.GroupId).Distinct());
			Dispose();
		}
	}

	/// <summary>
	/// A damaged file matches every video with the same first two thirds. That does not make those copies of
	/// each other, whatever the order in which the files are compared.
	/// </summary>
	[Fact]
	public void DamagedFiles_DoNotConnectDifferentVideos() {
		ScanInEveryOrder(NewEngine(), [
			("start-missing.mp4", [0, 2, 3]), ("cut-1.mp4", [1, 2, 0]), ("cut-2.mp4", [1, 2, 0]), ("good.mp4", [1, 2, 3]), ("other.mp4", [1, 2, 9])],
			(groups, order) => {
				Assert.True(groups["good.mp4"] == groups["start-missing.mp4"], order);
				Assert.True(groups["cut-1.mp4"] == groups["cut-2.mp4"], order);
				Assert.True(groups["good.mp4"] != groups.GetValueOrDefault("other.mp4"), order);
			});
	}

	/// <summary>
	/// The same with a file that is damaged at other moments in the group. It has too little in common with the other
	/// video to be compared, so the complete file has to keep that one out.
	/// </summary>
	[Fact]
	public void DamagedFilesInTheGroup_DoNotLetOtherVideosIn() {
		ScanInEveryOrder(NewEngine(frames: 6), [
			("damaged.mp4", [1, 2, 3, 0, 0, 7]), ("good.mp4", [1, 2, 3, 4, 5, 6]), ("cut.mp4", [1, 2, 3, 4, 5, 0]), ("other.mp4", [1, 2, 3, 4, 5, 9])],
			(groups, order) => Assert.True(groups.GetValueOrDefault("good.mp4") != groups.GetValueOrDefault("other.mp4"), order));
	}

	static void MakeBrighter(FileEntry entry, int by) {
		foreach (double key in entry.grayBytes.Keys.ToList())
			entry.grayBytes[key] = entry.grayBytes[key]?.Select(b => (byte)Math.Clamp(b + by, 0, 255)).ToArray();
	}

	/// <summary>The similarity shown is the one to the complete file, although the damaged ones are more like each other.</summary>
	[Fact]
	public void CompleteFile_IsTheMainFileOfItsGroup() {
		var engine = NewEngine();
		AddVideo("cut-1.mp4", 1, 2, 0);
		AddVideo("cut-2.mp4", 1, 2, 0);
		MakeBrighter(AddVideo("good.mp4", 1, 2, 3), 4);

		engine.ScanForDuplicates();

		Assert.Equal(3, engine.Duplicates.Count);
		Assert.All(engine.Duplicates, d => Assert.InRange(d.Similarity, 98f, 99f));
	}

	/// <summary>It matches only the first of two damaged files. As they are less complete, that does not speak against it.</summary>
	[Fact]
	public void CompleteFile_JoinsTheGroupOfADamagedOne() {
		var engine = NewEngine();
		AddVideo("cut-1.mp4", 1, 2, 0);
		MakeBrighter(AddVideo("cut-2.mp4", 1, 2, 0), 10);
		MakeBrighter(AddVideo("good.mp4", 1, 2, 3), -10);

		engine.ScanForDuplicates();

		Assert.Equal(["cut-1.mp4", "cut-2.mp4", "good.mp4"], engine.Duplicates.Select(d => Path.GetFileName(d.Path)));
		Assert.Single(engine.Duplicates.Select(d => d.GroupId).Distinct());
	}

	/// <param name="check">Gets the group of each file in the results, and the order of the files to name it in a failure.</param>
	void ScanInEveryOrder(ScanEngine engine, (string Name, int[] Frames)[] videos, Action<Dictionary<string, Guid>, string> check) {
		foreach (int[] order in Orders(videos.Length)) {
			foreach (int i in order)
				AddVideo(videos[i].Name, videos[i].Frames);

			engine.ScanForDuplicates();

			check(engine.Duplicates.ToDictionary(d => Path.GetFileName(d.Path), d => d.GroupId), string.Join(", ", order.Select(i => videos[i].Name)));
			Dispose();
		}

		static IEnumerable<int[]> Orders(int count) => count == 0 ? [[]] :
			Orders(count - 1).SelectMany(order => Enumerable.Range(0, count).Select(at => order.Take(at).Append(count - 1).Concat(order.Skip(at)).ToArray()));
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void OnlyTheCommonMomentsCount(bool usePHashing) {
		var engine = NewEngine();
		engine.Settings.UsePHashing = usePHashing;
		engine.Settings.PHashRequiredMatchingSampleRatio = 1f;
		var good = AddVideo("good.mp4", 1, 2, 3);

		Assert.False(AreDuplicates(engine, good, AddVideo("cut-other.mp4", 1, 9, 0), out _));
		Assert.False(AreDuplicates(engine, good, AddVideo("start-missing-other.mp4", 0, 9, 3), out _));
		Assert.False(AreDuplicates(engine, good, AddVideo("complete-other.mp4", 1, 2, 9), out _));
	}

	/// <summary>The missing moment counts neither as equal nor as different.</summary>
	[Fact]
	public void TheDifference_IsThatOfTheCommonMoments() {
		static byte[] Plain(byte brightness) {
			var frame = new byte[GrayBytesUtils.GrayByteValueLength];
			Array.Fill(frame, brightness);
			return frame;
		}
		var engine = NewEngine();
		FileEntry a = AddVideo("a.mp4", 1, 2, 3), b = AddVideo("b.mp4", 1, 2, 0);
		var positions = ScanEngine.BuildSamplePositions(3).Select(p => a.GetGrayBytesIndex(p)).ToArray();
		(a.grayBytes[positions[0]], b.grayBytes[positions[0]]) = (Plain(100), Plain(104));
		(a.grayBytes[positions[1]], b.grayBytes[positions[1]]) = (Plain(100), Plain(108));

		Assert.True(AreDuplicates(engine, a, b, out float difference));
		Assert.Equal(6f / 256, difference, 6);
	}

	/// <summary>By pHash the required share of matching positions is one of the common ones.</summary>
	[Fact]
	public void PHashQuorum_IsTakenOfTheCommonMoments() {
		var engine = NewEngine(frames: 5);
		engine.Settings.UsePHashing = true;
		engine.Settings.PHashRequiredMatchingSampleRatio = 0.6f;
		var good = AddVideo("good.mp4", 1, 2, 3, 4, 5);

		// Three of five positions have to match, but two of three in common.
		Assert.True(AreDuplicates(engine, good, AddVideo("cut.mp4", 1, 2, 9, 0, 0), out _));
		Assert.False(AreDuplicates(engine, good, AddVideo("complete.mp4", 1, 2, 9, 9, 9), out _));
		Assert.False(AreDuplicates(engine, good, AddVideo("cut-other.mp4", 1, 9, 9, 0, 0), out _));
	}

	[Fact]
	public void Snapshot_NeedsHalfOfTheMoments_AndAllOfThemSampled() {
		var engine = NewEngine();
		FileEntry cut = AddVideo("cut.mp4", 1, 2, 0), broken = AddVideo("broken.mp4", 1, 0, 0), unfinished = AddVideo("unfinished.mp4", 1, 2, 3);
		unfinished.grayBytes.Remove(75);

		Assert.True(engine.TryBuildCompareSnapshot(cut, usePHashing: true));
		Assert.Equal([true, true, false], cut.compareGray!.Select(g => g != null));
		Assert.Equal([true, true, false], cut.comparePHashes!.Select(h => h != null));
		Assert.False(engine.TryBuildCompareSnapshot(broken, usePHashing: false));
		Assert.False(engine.TryBuildCompareSnapshot(unfinished, usePHashing: false));
	}

	[Theory]
	[InlineData(false, false)]
	[InlineData(true, false)]
	[InlineData(false, true)]
	public void MirroredIncompleteCopy_IsFound(bool usePHashing, bool combined) {
		var engine = NewEngine();
		engine.Settings.CompareHorizontallyFlipped = true;
		(engine.Settings.UsePHashing, engine.Settings.CombineGrayscaleAndPHash) = (usePHashing, combined);
		AddVideo("good.mp4", 1, 2, 3);
		foreach (string name in new[] { "mirrored.mp4", "mirrored-2.mp4" }) {
			FileEntry mirrored = AddVideo(name, 1, 2, 0);
			foreach (double key in mirrored.grayBytes.Keys.ToList())
				if (mirrored.grayBytes[key] is { } frame)
					mirrored.grayBytes[key] = GrayBytesUtils.FlipGrayScale(frame);
		}

		engine.ScanForDuplicates();

		Assert.Equal(3, engine.Duplicates.Count);
		Assert.Single(engine.Duplicates.Select(d => d.GroupId).Distinct());
	}

	/// <summary>Files longer and shorter than the full second are compared by the extra samples of the shorter one.</summary>
	[Fact]
	public void IncompleteCopyOnTheOtherSideOfAFullSecond_IsFound() {
		var engine = NewEngine();
		FileEntry shorter = AddVideo("shorter.mp4", 11, 12, 13), longer = AddVideo("longer.mp4", 1, 2, 3);
		shorter.mediaInfo!.SetDuration(99.9);
		longer.mediaInfo!.SetDuration(100.1);
		shorter.grayBytes.Clear();
		foreach (float p in ScanEngine.BuildSamplePositions(3))
			shorter.grayBytes[shorter.GetGrayBytesIndex(p)] = Picture((int)(20 * p));
		FileEntry next = shorter.ForNextFullSecond(0)!;
		int seed = 1;
		foreach (float p in ScanEngine.BuildSamplePositions(3))
			next.grayBytes[next.GetGrayBytesIndex(p)] = seed == 3 ? null : Picture(seed++);

		engine.ScanForDuplicates();

		Assert.Equal(2, engine.Duplicates.Count);
	}

	[Fact]
	public void Marks_FilesThatCannotBeReadAtASampledMoment() {
		var engine = NewEngine();
		FileEntry good = AddVideo("good.mp4", 1, 2, 3), cut = AddVideo("cut.mp4", 1, 2, 0), failed = AddVideo("failed.mp4", 1, 2, 3),
			gapElsewhere = AddVideo("gap-elsewhere.mp4", 1, 2, 3), image = AddVideo("image.jpg", 1);
		failed.Flags.Set(EntryFlags.ThumbnailError);
		gapElsewhere.grayBytes[99] = null; // sampled for another length or number of frames
		image.IsImage = true;
		image.grayBytes.Clear();
		image.grayBytes[0] = null;
		foreach (FileEntry entry in added)
			engine.Duplicates.Add(new DuplicateItem(entry, 0f, Guid.NewGuid(), DuplicateFlags.Flipped));

		engine.MarkIncompleteFiles();

		Assert.Equal([cut.Path, failed.Path], engine.Duplicates.Where(d => d.IsIncomplete).Select(d => d.Path).Order());
		Assert.All(engine.Duplicates, d => Assert.True(d.Flags.HasFlag(DuplicateFlags.Flipped)));
		Assert.NotNull(good.grayBytes[50]);
	}

	/// <summary>What the header of a damaged file says is no best value of the group.</summary>
	[Fact]
	public void BestValues_AreThoseOfCompleteFiles() {
		static DuplicateItem Item(Guid group, string path, decimal bitRate, int frameSize, long size, bool incomplete = false) => new() {
			GroupId = group, Path = path, BitRateKbs = bitRate, FrameSizeInt = frameSize, SizeLong = size, Duration = TimeSpan.FromSeconds(size),
			Flags = incomplete ? DuplicateFlags.Incomplete : DuplicateFlags.None,
		};
		var engine = new ScanEngine();
		Guid mixed = Guid.NewGuid(), damaged = Guid.NewGuid();
		DuplicateItem[] items = [
			Item(mixed, "good", 500, 800, 10), Item(mixed, "worse", 400, 700, 20), Item(mixed, "cut", 900, 1600, 5, incomplete: true),
			Item(damaged, "cut better", 900, 1600, 5, incomplete: true), Item(damaged, "cut worse", 400, 700, 7, incomplete: true)];
		foreach (var item in items)
			engine.Duplicates.Add(item);

		engine.HighlightBestMatches();

		Assert.Equal(["cut better", "good"], items.Where(i => i.IsBestBitRateKbs).Select(i => i.Path).Order());
		Assert.Equal(["cut better", "good"], items.Where(i => i.IsBestFrameSize).Select(i => i.Path).Order());
		Assert.Equal(["cut better", "good"], items.Where(i => i.IsBestSize).Select(i => i.Path).Order());
		Assert.Equal(["cut worse", "worse"], items.Where(i => i.IsBestDuration).Select(i => i.Path).Order());
	}
}
