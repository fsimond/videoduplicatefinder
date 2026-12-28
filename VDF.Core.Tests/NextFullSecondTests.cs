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
// End-to-end cover for Settings.ExcludeHardLinks in the main compare (#904 follow-up): two real
using System.Text;
using MemoryPack;
using VDF.Core.FFTools;
using VDF.Core.Utils;

namespace VDF.Core.Tests;

// Sample positions are a share of the length in whole seconds, so copies of 10.98 s and 11.02 s
// (10 and 11 whole seconds) were sampled half a second apart and often missed. The shorter one
// now has samples for 11 s as well, and the pair is compared with those.
[Collection("DatabaseUtils")] // ScanForDuplicates reads the shared static database
public sealed partial class NextFullSecondTests : IDisposable {

	readonly List<FileEntry> added = new();
	readonly string dir = Path.Combine(Path.GetTempPath(), "vdf-next-second-" + Guid.NewGuid().ToString("N"));
	long nextSize = 1000;

	public void Dispose() {
		foreach (var e in added)
			DatabaseUtils.Database.Remove(e);
	}

	/// <summary>Noise: pictures of different seeds are far below any similarity limit.</summary>
	static byte[] Picture(int seed) {
		var frame = new byte[GrayBytesUtils.Side * GrayBytesUtils.Side];
		new Random(seed).NextBytes(frame);
		return frame;
	}

	/// <param name="atNextSecond">The sample for the next full second, for a video that ends just before one.</param>
	FileEntry AddVideo(string name, double seconds, byte[] frame, byte[]? atNextSecond = null, bool exactLengthKnown = true) {
		var info = new MediaInfo();
		info.SetDuration(seconds);
		if (!exactLengthKnown)
			info.ExactDuration = null;
		var entry = new FileEntry {
			_Path = Path.Combine(dir, name),
			Folder = dir,
			FileSize = nextSize++, // distinct sizes: never treated as hard links
			invalid = false,
			mediaInfo = info,
		};
		entry.grayBytes[entry.GetGrayBytesIndex(0.5f)] = frame;
		if (entry.ForNextFullSecond(0) is { } next)
			next.grayBytes[next.GetGrayBytesIndex(0.5f)] = atNextSecond;
		DatabaseUtils.Database.Add(entry);
		added.Add(entry);
		return entry;
	}

	static ScanEngine NewEngine() {
		var engine = new ScanEngine();
		engine.Settings.ThumbnailCount = 1;
		engine.positionList.Add(0.5f);
		engine.Settings.Percent = 95f;
		engine.ElapsedTimer.Start();
		return engine;
	}

	[Theory]
	[InlineData(10.98, 0, 11)]
	[InlineData(10.75, 0, 11)]    // exactly at the margin
	[InlineData(10.74, 0, null)]
	[InlineData(11.00, 0, null)]
	[InlineData(11.02, 0, null)]
	[InlineData(0, 0, null)]      // the container states no length
	[InlineData(10.98, 60, 11)]
	[InlineData(10.98, 11, 11)]
	[InlineData(10.98, 10, null)] // sampling stops at 10 s for both lengths
	[InlineData(10.98, 5, null)]
	public void AppliesToVideosThatEndJustBeforeAFullSecond(double seconds, double maxSamplingSeconds, int? expected) {
		var entry = new FileEntry { _Path = "video.mp4", mediaInfo = new MediaInfo() };
		entry.mediaInfo.SetDuration(seconds);

		Assert.Equal(expected, entry.ForNextFullSecond(maxSamplingSeconds)?.mediaInfo!.Duration.TotalSeconds);
	}

	[Fact]
	public void DoesNotApplyToImagesAndUnknownLengths() {
		var entry = new FileEntry { _Path = "video.mp4", mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(10) } };
		Assert.Null(entry.ForNextFullSecond(0)); // probed by an older version

		entry.mediaInfo.SetDuration(10.98);
		Assert.NotNull(entry.ForNextFullSecond(0));
		entry.IsImage = true;
		Assert.Null(entry.ForNextFullSecond(0));
	}

	[Fact]
	public void SharesTheSamplesButNotTheFlags() {
		var entry = new FileEntry { _Path = "video.mp4", mediaInfo = new MediaInfo() };
		entry.mediaInfo.SetDuration(10.98);
		FileEntry next = entry.ForNextFullSecond(0)!;

		next.grayBytes[5.5] = Picture(1);
		next.Flags.Set(EntryFlags.ThumbnailError);

		Assert.Same(next.grayBytes[5.5], entry.grayBytes[5.5]);
		Assert.False(entry.Flags.Has(EntryFlags.ThumbnailError));
	}

	[Theory]
	[InlineData(false, false)]
	[InlineData(true, false)]
	[InlineData(false, true)]
	public void CopiesOnBothSidesOfAFullSecond_AreFound(bool usePHashing, bool combined) {
		AddVideo("shorter.mp4", 10.98, Picture(1), atNextSecond: Picture(2));
		AddVideo("longer.mp4", 11.02, Picture(2));
		var engine = NewEngine();
		engine.Settings.UsePHashing = usePHashing;
		engine.Settings.CombineGrayscaleAndPHash = combined;

		engine.ScanForDuplicates();

		Assert.Equal(2, engine.Duplicates.Count);
		Assert.Single(engine.Duplicates.Select(d => d.GroupId).Distinct());
		Assert.All(engine.Duplicates, d => Assert.Equal(100f, d.Similarity));
	}

	/// <summary>The same two files as an older version left them: their samples do not match.</summary>
	[Fact]
	public void WithoutTheExtraSample_TheyAreMissed() {
		AddVideo("shorter.mp4", 10.98, Picture(1), exactLengthKnown: false);
		AddVideo("longer.mp4", 11.02, Picture(2));
		var engine = NewEngine();

		engine.ScanForDuplicates();

		Assert.Empty(engine.Duplicates);
	}

	[Fact]
	public void MirroredCopy_IsFoundInEitherOrder() {
		var shorter = AddVideo("shorter.mp4", 10.98, Picture(1), atNextSecond: Picture(2));
		var longer = AddVideo("longer.mp4", 11.02, GrayBytesUtils.FlipGrayScale(Picture(2)));
		var engine = NewEngine();
		engine.Settings.CompareHorizontallyFlipped = true;

		engine.ScanForDuplicates();

		Assert.Equal(2, engine.Duplicates.Count);
		Assert.Contains(engine.Duplicates, d => d.Flags.HasFlag(DuplicateFlags.Flipped));

		// The scan met them in one order only.
		Assert.True(engine.TryBuildCompareSnapshot(shorter, usePHashing: false));
		Assert.True(engine.TryBuildCompareSnapshot(longer, usePHashing: false));
		foreach (var (a, b) in new[] { (shorter, longer), (longer, shorter) }) {
			Assert.True(engine.CheckAcrossFullSecond(a, b, out float difference, out DuplicateFlags flags));
			Assert.Equal(0f, difference);
			Assert.Equal(DuplicateFlags.Flipped, flags);
		}
		engine.Settings.CompareHorizontallyFlipped = false;
		Assert.False(engine.CheckAcrossFullSecond(shorter, longer, out _, out _));
	}

	static string[] Groups(ScanEngine engine) => engine.Duplicates
		.GroupBy(d => d.GroupId, d => Path.GetFileNameWithoutExtension(d.Path))
		.Select(g => string.Join(" ", g.Order()))
		.Order().ToArray();

	[Fact]
	public void MoreCopies_FormOneGroup() {
		AddVideo("a.mp4", 10.98, Picture(1), atNextSecond: Picture(2));
		AddVideo("b.mp4", 10.90, Picture(1), atNextSecond: Picture(2));
		AddVideo("c.mp4", 11.02, Picture(2));
		AddVideo("d.mp4", 11.30, Picture(2));
		var engine = NewEngine();

		engine.ScanForDuplicates();

		Assert.Equal(["a b c d"], Groups(engine));
	}

	/// <summary>The files of a large group are not all compared again, so the matches that were found before have to do.</summary>
	[Fact]
	public void OutlierOfALargeGroup_KnowsTheseMatches() {
		for (int i = 0; i < MatchGroups.MaxCompared; i++)
			AddVideo($"twelve{i}.mp4", 12.02, Picture(2));
		AddVideo("a.mp4", 11.02, Picture(2));
		AddVideo("b.mp4", 11.30, Picture(2));
		AddVideo("shorter.mp4", 10.98, Picture(1), atNextSecond: Picture(2));
		var engine = NewEngine();

		engine.ScanForDuplicates();

		Assert.Equal(MatchGroups.MaxCompared + 3, engine.Duplicates.Count);
		var shorter = engine.Duplicates.Single(d => d.Path.EndsWith("shorter.mp4"));
		Assert.Equal(["a.mp4", "b.mp4"], engine.Duplicates.Where(shorter.Matches).Select(d => Path.GetFileName(d.Path)).Order());
	}

	/// <summary>One of the two copies in the lower group ends just before 11 s: half of the pairs match.</summary>
	[Theory]
	[InlineData(1)]
	[InlineData(2)]
	[InlineData(3)]
	public void MatchBringsThePartnersOfBothVideosAlong(int longerCopies) {
		AddVideo("a.mp4", 10.98, Picture(1), atNextSecond: Picture(2));
		AddVideo("b.mp4", 10.40, Picture(1));
		for (int i = 0; i < longerCopies; i++)
			AddVideo($"c{i}.mp4", 11.02 + i * 0.1, Picture(2));
		var engine = NewEngine();

		engine.ScanForDuplicates();

		Assert.Equal(["a b " + string.Join(" ", Enumerable.Range(0, longerCopies).Select(i => "c" + i))], Groups(engine));
	}

	/// <summary>
	/// One match among groups that otherwise differ joins nothing, and above all it takes nobody
	/// away: the video stays with the copies it was found with.
	/// </summary>
	[Fact]
	public void SingleMatchBetweenLargerGroups_LeavesBothAsTheyAre() {
		AddVideo("a.mp4", 10.98, Picture(1), atNextSecond: Picture(2));
		AddVideo("b.mp4", 10.40, Picture(1));
		AddVideo("c.mp4", 10.50, Picture(1));
		AddVideo("d.mp4", 11.02, Picture(2));
		AddVideo("e.mp4", 11.30, Picture(2));
		var engine = NewEngine();

		engine.ScanForDuplicates();

		Assert.Equal(["a b c", "d e"], Groups(engine));
	}

	/// <summary>
	/// A video that is in no group yet must not miss the results because its match is grouped with
	/// copies that were sampled at other moments.
	/// </summary>
	[Fact]
	public void SingleVideo_JoinsTheGroupOfItsMatch() {
		AddVideo("a.mp4", 10.98, Picture(1), atNextSecond: Picture(2));
		AddVideo("b.mp4", 10.40, Picture(1));
		AddVideo("c.mp4", 10.50, Picture(1));
		AddVideo("d.mp4", 11.02, Picture(2));
		var engine = NewEngine();

		engine.ScanForDuplicates();

		Assert.Equal(["a b c d"], Groups(engine));
	}

	/// <summary>The regular samples of copies are of different moments, but can match as well.</summary>
	[Fact]
	public void Similarity_IsTheOneAtTheSameMoments_WhenThatIsBetter() {
		byte[] almostTheSame = Picture(2);
		Array.Clear(almostTheSame, 0, 40);
		AddVideo("shorter.mp4", 10.98, almostTheSame, atNextSecond: Picture(2));
		AddVideo("longer.mp4", 11.02, Picture(2));
		var engine = NewEngine();

		engine.ScanForDuplicates();

		Assert.Equal([100f, 100f], engine.Duplicates.Select(d => d.Similarity));
	}

	/// <summary>All of them match "a", the main file, but only "c" is the same. For "d" that is known from its extra sample.</summary>
	[Fact]
	public void Similarity_IsTheOneToTheMainFile() {
		byte[] almostTheSame = Picture(2);
		Array.Clear(almostTheSame, 0, 40);
		AddVideo("a.mp4", 11.02, almostTheSame);
		AddVideo("b.mp4", 11.30, Picture(2));
		AddVideo("c.mp4", 11.40, almostTheSame);
		AddVideo("d.mp4", 10.98, Picture(1), atNextSecond: Picture(2));
		var engine = NewEngine();

		engine.ScanForDuplicates();

		Assert.Equal(["a b c d"], Groups(engine));
		float[] similarities = engine.Duplicates.Select(d => d.Similarity).ToArray();
		Assert.Equal((100f, 100f), (similarities[0], similarities[2]));
		Assert.InRange(similarities[1], 95f, 99.9f);
		Assert.Equal(similarities[1], similarities[3]);
	}

	/// <summary>It matches just one of them, but without the group it would be missing from the results.</summary>
	[Fact]
	public void SingleVideo_JoinsTheGroupOfItsMatch_WhenTheOthersDifferAtTheSameMoments() {
		AddVideo("a.mp4", 10.98, Picture(1), atNextSecond: Picture(2));
		AddVideo("b.mp4", 10.97, Picture(1), atNextSecond: Picture(3));
		AddVideo("c.mp4", 10.96, Picture(1), atNextSecond: Picture(4));
		AddVideo("d.mp4", 11.02, Picture(2));
		var engine = NewEngine();

		engine.ScanForDuplicates();

		Assert.Equal(["a b c d"], Groups(engine));
	}

	[Fact]
	public void FolderRule_AppliesToTheseMatchesToo() {
		AddVideo("shorter.mp4", 10.98, Picture(1), atNextSecond: Picture(2));
		AddVideo("longer.mp4", 11.02, Picture(2));
		var engine = NewEngine();
		engine.Settings.FolderMatchMode = FolderMatchMode.DifferentFolderOnly;

		engine.ScanForDuplicates();

		Assert.Empty(engine.Duplicates);
	}

	/// <summary>Samples of an older sampling version show other frames.</summary>
	[Fact]
	public void DifferentSamplingVersions_AreNotCompared() {
		AddVideo("shorter.mp4", 10.98, Picture(1), atNextSecond: Picture(2)).SamplingMode = VideoSamplingMode.FastDecodeV3;
		AddVideo("longer.mp4", 11.02, Picture(2)).SamplingMode = VideoSamplingMode.FullDecodeV3;
		var engine = NewEngine();

		engine.ScanForDuplicates();

		Assert.Empty(engine.Duplicates);
	}

	[Fact]
	public void OtherVideos_StayOut() {
		AddVideo("shorter.mp4", 10.98, Picture(1), atNextSecond: Picture(3));
		AddVideo("longer.mp4", 11.02, Picture(2));
		// Two whole seconds up: its samples show other moments, the match is a coincidence.
		AddVideo("much-longer.mp4", 12.02, Picture(3));
		var engine = NewEngine();

		engine.ScanForDuplicates();

		Assert.Empty(engine.Duplicates);
	}

	/// <summary>An extra sample that could not be read (stored as null) changes nothing else.</summary>
	[Fact]
	public void WithoutAReadableExtraSample_ComparesAsUsual() {
		AddVideo("a.mp4", 10.98, Picture(1), atNextSecond: null);
		AddVideo("b.mp4", 10.40, Picture(1));
		AddVideo("c.mp4", 11.02, Picture(2));
		var engine = NewEngine();

		engine.ScanForDuplicates();

		Assert.Equal(["a b"], Groups(engine));
	}

	/// <summary>
	/// In whole seconds, 3.98 s and 4.02 s are a third apart: past the default tolerance of 20%, so
	/// such short copies were never compared. The same holds for longer ones with a small tolerance.
	/// </summary>
	[Theory]
	[InlineData(3.98, 4.02, 20, false)]
	[InlineData(3.98, 4.02, 20, true)]
	[InlineData(10.98, 11.02, 1, false)]
	[InlineData(10.98, 11.02, 1, true)]
	[InlineData(10.98, 11.02, 0, false, false)]
	[InlineData(10.76, 11.9, 5, false, false)]
	public void LengthsAreCompared_WithTheirFractions(double shorter, double longer, double tolerancePercent, bool largeLibrary, bool expected = true) {
		AddVideo("shorter.mp4", shorter, Picture(1), atNextSecond: Picture(2));
		AddVideo("longer.mp4", longer, Picture(2));
		if (largeLibrary) // compared by length buckets instead of all with all
			for (int i = 0; i < ScanEngine.BucketActivationThreshold; i++)
				AddVideo($"filler{i}.mp4", 1000 + 30 * i, Picture(10 + i));
		var engine = NewEngine();
		engine.Settings.PercentDurationDifference = tolerancePercent;
		if (largeLibrary)
			engine.Settings.DurationDifferenceMaxSeconds = 20; // keeps the fillers from being compared with each other

		engine.ScanForDuplicates();

		Assert.Equal(expected ? ["longer shorter"] : [], Groups(engine));
	}

	[Theory]
	[InlineData("\"duration\": \"10.980000\"", 10, 10.98)]
	[InlineData("\"duration\": \"5000.000000\"", 5000, 5000)]
	[InlineData("\"duration\": \"0.033367\"", 0, 0.033367)]
	[InlineData("\"bit_rate\": \"128000\"", 0, 0)] // probed, but the container states no length
	public void Ffprobe_LengthIsKeptInWholeSecondsAndExactly(string formatField, double wholeSeconds, double exactSeconds) {
		string json = $$"""{ "streams": [ { "index": 0, "codec_type": "video", "width": 320, "height": 240 } ], "format": { {{formatField}} } }""";

		MediaInfo info = FFProbeJsonReader.Read(Encoding.UTF8.GetBytes(json), "sample.mp4");

		Assert.Equal(TimeSpan.FromSeconds(wholeSeconds), info.Duration);
		Assert.Equal(TimeSpan.FromSeconds(exactSeconds), info.ExactDuration);
	}

	/// <summary>Media info as stored before the exact length was kept.</summary>
	[MemoryPackable(GenerateType.VersionTolerant)]
	public partial class MediaInfoWithoutExactDuration {
		[MemoryPackOrder(0)] public MediaInfo.StreamInfo[] Streams { get; set; } = [];
		[MemoryPackOrder(1)] public TimeSpan Duration { get; set; }
	}

	[Fact]
	public void Database_KeepsTheExactLength_AndReadsOlderEntries() {
		var info = new MediaInfo { Streams = [new MediaInfo.StreamInfo { Width = 320 }] };
		info.SetDuration(10.98);

		byte[] stored = MemoryPackSerializer.Serialize(info);
		Assert.Equal(TimeSpan.FromSeconds(10.98), MemoryPackSerializer.Deserialize<MediaInfo>(stored)!.ExactDuration);
		// An older version still reads what this one wrote.
		var readByOlder = MemoryPackSerializer.Deserialize<MediaInfoWithoutExactDuration>(stored)!;
		Assert.Equal(TimeSpan.FromSeconds(10), readByOlder.Duration);
		Assert.Equal(320, readByOlder.Streams[0].Width);

		byte[] older = MemoryPackSerializer.Serialize(new MediaInfoWithoutExactDuration { Duration = TimeSpan.FromSeconds(10) });
		var readFromOlder = MemoryPackSerializer.Deserialize<MediaInfo>(older)!;
		Assert.Equal(TimeSpan.FromSeconds(10), readFromOlder.Duration);
		Assert.Null(readFromOlder.ExactDuration);
	}
}
