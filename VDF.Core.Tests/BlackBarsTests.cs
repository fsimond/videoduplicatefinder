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

using System.Numerics;
using VDF.Core.pHash;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.Core.Tests;

/// <summary>
/// Copies with black bars around the picture: a film in its own shape, an old series in a wide video, a phone
/// held upright. The picture fills fewer of the 32x32 pixels of a frame there. Pixel by pixel, such a copy has
/// little in common with one without bars, and any two videos with the same large bars have a lot.
/// </summary>
[Collection("DatabaseUtils")] // ScanForDuplicates reads the shared static database
public sealed class BlackBarsTests : IDisposable {
	const int Side = GrayBytesUtils.Side;

	/// <summary>Where the picture lies, in pixels of the frame.</summary>
	internal static readonly Dictionary<string, PictureArea> Areas = new() {
		["none"] = PictureArea.Whole,
		["1.85:1"] = new(0.62f, 31.38f, 0, Side),
		["2.39:1"] = new(4.1f, 27.9f, 0, Side),
		["4:3"] = new(0, Side, 4, 28),
		["upright"] = new(0, Side, 10.94f, 21.06f),
		["narrow"] = new(0, Side, 12.15f, 19.85f),
		["all sides"] = new(4, 28, 4, 28),
		["small"] = new(11, 21, 9, 23),
		["tiny"] = new(0, Side, 13.5f, 18.5f),
		["uneven"] = new(0, Side, 3, 26.5f),
	};

	internal delegate float Picture(float x, float y);

	long nextSize = 1000;

	public void Dispose() => DatabaseUtils.Database.Clear();

	/// <summary>A made-up picture of soft shapes, another one for every seed. Places in it go from 0 to 1.</summary>
	internal static Picture Shapes(int seed, float brightness = 128, float contrast = 60) {
		var random = new Random(seed);
		float Next(float limit) => (random.NextSingle() * 2 - 1) * limit;
		var waves = Enumerable.Range(0, 10).Select(_ => (X: Next(2.5f), Y: Next(2.5f), Phase: Next(MathF.PI))).ToArray();
		return (x, y) => brightness + contrast * waves.Sum(w => MathF.Cos(MathF.Tau * (w.X * x + w.Y * y) + w.Phase)) / MathF.Sqrt(5);
	}

	/// <summary>The frame of a video that shows a picture there: every pixel is the mean of what it covers.</summary>
	internal static byte[] Frame(Picture picture, PictureArea area) {
		const int Points = 4;
		var frame = new byte[Side * Side];
		for (int i = 0; i < frame.Length; i++) {
			float sum = 0;
			for (int point = 0; point < Points * Points; point++) {
				float x = (i % Side + (point % Points + 0.5f) / Points - area.Left) / (area.Right - area.Left);
				float y = (i / Side + (point / Points + 0.5f) / Points - area.Top) / (area.Bottom - area.Top);
				if (x is >= 0 and < 1 && y is >= 0 and < 1)
					sum += Math.Clamp(picture(x, y), 0, 255);
			}
			frame[i] = (byte)MathF.Round(sum / (Points * Points));
		}
		return frame;
	}

	internal static byte[] Frame(int seed, string bars) => Frame(Shapes(seed), Areas[bars]);

	/// <summary>A dim picture. Between large bars, it leaves more than 80% of the frame black.</summary>
	static byte[] NightFrame(int seed, string bars) => Frame(Shapes(seed, brightness: 40, contrast: 25), Areas[bars]);

	static float Difference(byte[] a, byte[] b) {
		FrameDifference difference = default;
		difference.Add(a, b, ignoreBlackPixels: false, ignoreWhitePixels: false);
		return difference.Value;
	}

	static void AssertNear(PictureArea expected, PictureArea actual, float distance) {
		(float, float)[] edges = [(expected.Top, actual.Top), (expected.Bottom, actual.Bottom), (expected.Left, actual.Left), (expected.Right, actual.Right)];
		Assert.True(edges.All(e => Math.Abs(e.Item1 - e.Item2) <= distance), $"{actual} is not where the picture is: {expected}");
	}

	// ── Finding the bars ────────────────────────────────────────────────────

	[Theory]
	[InlineData("none", 0f)]
	[InlineData("1.85:1", 0.25f)]
	[InlineData("2.39:1", 0.5f)]
	[InlineData("4:3", 0.7f)]
	[InlineData("upright", 0.7f)]
	[InlineData("all sides", 0.7f)]
	[InlineData("uneven", 0.7f)]
	public void Find_TellsWhereThePictureLies(string bars, float distance) =>
		Assert.All(Enumerable.Range(1, 15), seed => AssertNear(Areas[bars], BlackBars.Find([Frame(seed, bars)]), distance));

	/// <summary>How bright a row or column at the edge is tells how much of it shows the picture, even when it counts as black.</summary>
	[Theory]
	[InlineData(4f)]
	[InlineData(3.75f)]
	[InlineData(3.5f)]
	[InlineData(3.25f)]
	public void Find_MeasuresPartsOfPixels(float bar) {
		PictureArea wide = new(bar, Side - bar, 0, Side), narrow = new(0, Side, bar, Side - bar);
		AssertNear(wide, BlackBars.Find([Frame((_, _) => 120, wide)]), 0.05f);
		AssertNear(narrow, BlackBars.Find([Frame((_, _) => 120, narrow)]), 0.05f);
	}

	/// <summary>Dark scenes have black edges as well.</summary>
	[Fact]
	public void Find_BarsAreBlackInAllFrames() {
		byte[] first = Frame(1, "2.39:1"), second = Frame(2, "2.39:1");
		AssertNear(Areas["2.39:1"], BlackBars.Find([first, null, second]), 0.5f);
		Assert.Equal(PictureArea.Whole, BlackBars.Find([first, Frame(3, "none"), second]));
	}

	[Fact]
	public void Find_BlackOnOneSideOnly_IsNoBar() {
		Assert.Equal(PictureArea.Whole, BlackBars.Find([Frame(Shapes(1), new(6, Side, 0, Side))]));
		Assert.Equal(PictureArea.Whole, BlackBars.Find([Frame(Shapes(1), new(0, Side, 0, 25))]));
		Assert.Equal(PictureArea.Whole, BlackBars.Find([new byte[Side * Side]]));
	}

	/// <summary>A bright line or spot on black can have any size and place. Whatever is made of it, it is no error.</summary>
	[Fact]
	public void AnyFrame_CanBeCompared() {
		var random = new Random(1);
		var frames = Enumerable.Range(0, 500).Select(_ => {
			float width = random.NextSingle() * random.Next(1, 33), height = random.NextSingle() * random.Next(1, 33);
			float left = random.NextSingle() * (Side - width), top = random.NextSingle() * (Side - height);
			return Frame((_, _) => 200, new(top, top + height, left, left + width));
		}).ToArray();
		int cutOff = 0;
		foreach (var (a, b) in frames.Zip(frames.Skip(1))) {
			var bars = new BarsOfPair(new([a]), flipped: false, new([b]));
			_ = bars.LookAlike;
			if (bars.AreaA.IsTooSmall || bars.AreaB.IsTooSmall)
				continue;
			Assert.NotNull(BlackBars.CutOff([a], bars.AreaA, [b], bars.AreaB).A[0]);
			cutOff++;
		}
		Assert.InRange(cutOff, 100, 400);
	}

	/// <summary>Subtitles below the picture, or the logo of a channel beside it.</summary>
	[Theory]
	[InlineData("2.39:1", 29, 30, 9, 23)]
	[InlineData("2.39:1", 1, 3, 26, 30)]
	[InlineData("4:3", 2, 5, 0, 3)]
	[InlineData("upright", 20, 24, 23, 29)]
	public void Find_TextInABar_IsNotThePicture(string bars, int top, int bottom, int left, int right) {
		byte[] frame = Frame(1, bars);
		for (int row = top; row <= bottom; row++)
			frame.AsSpan(row * Side + left, right - left + 1).Fill(220);
		AssertNear(Areas[bars], BlackBars.Find([frame]), 0.7f);
	}

	/// <summary>Such frames are marked and left out of every scan: they look alike in all videos. Black bars alone are no reason for it.</summary>
	[Theory]
	[InlineData("narrow", 40, false)]
	[InlineData("upright", 40, false)]
	[InlineData("upright", 0, true)]
	[InlineData("small", 128, true)] // a logo or a line of text on black
	[InlineData("tiny", 128, true)]
	[InlineData("none", 0, true)]
	public void AreTooDark_JudgesThePictureBetweenTheBars(string bars, float brightness, bool expected) {
		byte[] frame = Frame(Shapes(1, brightness, contrast: 25), Areas[bars]);
		Assert.False(GrayBytesUtils.VerifyGrayScaleValues(frame));
		Assert.Equal(expected, BlackBars.AreTooDark([frame]));
		Assert.False(BlackBars.AreTooDark([frame, Frame(1, "none")]));
	}

	[Fact]
	public void CountSharedBars_CountsWhatIsBlackInBoth() {
		PictureArea wide = Areas["2.39:1"], old = Areas["4:3"];
		Assert.Equal(8 * Side, PictureArea.CountSharedBars(wide, wide)); // rows that show a bit of the picture are no bar
		Assert.Equal(8 * Side, PictureArea.CountSharedBars(old, old));
		Assert.Equal(8 * 8, PictureArea.CountSharedBars(wide, old));
		Assert.Equal(0, PictureArea.CountSharedBars(wide, PictureArea.Whole));
	}

	// ── Cutting them off ────────────────────────────────────────────────────

	/// <summary>The edges are found to within half a pixel or so. Only after moving them do the pictures fit.</summary>
	[Theory]
	[InlineData("1.85:1", "none")]
	[InlineData("2.39:1", "none")]
	[InlineData("4:3", "none")]
	[InlineData("upright", "none")]
	[InlineData("all sides", "none")]
	[InlineData("uneven", "none")]
	[InlineData("2.39:1", "4:3")]
	[InlineData("upright", "2.39:1")]
	public void CutOff_LeavesTheSamePicture(string barsA, string barsB) => Assert.All(Enumerable.Range(1, 15), seed => {
		byte[]?[] a = [Frame(seed, barsA), null], b = [Frame(seed, barsB), Frame(1, barsB)];
		PictureArea areaA = BlackBars.Find(a), areaB = BlackBars.Find([b[0]]);
		var (cutA, cutB) = BlackBars.CutOff(a, areaA, b, areaB);
		Assert.InRange(Difference(cutA[0]!, cutB[0]!), 0f, 0.025f);
		Assert.True(cutA[1] == null && cutB[1] == null);

		var (reversedB, reversedA) = BlackBars.CutOff(b, areaB, a, areaA);
		Assert.Equal(cutA[0]!, reversedA[0]!);
		Assert.Equal(cutB[0]!, reversedB[0]!);
	});

	/// <summary>A dark sky looks like a part of the bar above it. Compared with another copy, it does not.</summary>
	[Theory]
	[InlineData("2.39:1", "none")]
	[InlineData("2.39:1", "4:3")]
	[InlineData("2.39:1", "upright")]
	public void CutOff_FindsThePartOfThePictureThatIsAsDarkAsTheBar(string barsA, string barsB) => Assert.All(Enumerable.Range(1, 15), seed => {
		Picture shapes = Shapes(seed), picture = (x, y) => y < 0.07f ? 20 : shapes(x, y);
		byte[][] a = [Frame(picture, Areas[barsA])], b = [Frame(picture, Areas[barsB])];
		PictureArea areaA = BlackBars.Find(a), areaB = Areas[barsB];
		Assert.InRange(areaA.Top, Areas[barsA].Top + 1, Areas[barsA].Top + 2.5f);
		var (cutA, cutB) = BlackBars.CutOff(a, areaA, b, areaB);
		Assert.InRange(Difference(cutA[0]!, cutB[0]!), 0f, 0.03f);
	});

	/// <summary>A scan does this for thousands of pairs on all cores, and collecting much garbage would stop all of them.</summary>
	[Fact]
	public void CutOff_LeavesLittleGarbage() {
		static long Garbage(Action action) {
			long garbage = 0;
			var thread = new Thread(() => {
				action(); // makes the matrices of this thread
				long before = GC.GetAllocatedBytesForCurrentThread();
				action();
				garbage = GC.GetAllocatedBytesForCurrentThread() - before;
			});
			thread.Start();
			thread.Join();
			return garbage;
		}
		const int Result = Side * Side; // the bytes of one frame
		byte[][] a = [Frame(1, "upright"), Frame(2, "upright")], b = [Frame(1, "2.39:1"), Frame(2, "2.39:1")];
		Assert.InRange(Garbage(() => BlackBars.CutOff(a[0], Areas["upright"])), Result, 3 * Result);
		Assert.InRange(Garbage(() => BlackBars.CutOff(a, Areas["upright"], b, Areas["2.39:1"])), 4 * Result, 20 * Result);
	}

	// ── Comparing files ─────────────────────────────────────────────────────

	/// <summary>Files that cannot be read in places are judged by the frames they both have.</summary>
	[Fact]
	public void LookAlike_ComparesTheFramesOfBoth() {
		byte[] first = Frame(1, "none"), second = Frame(2, "none"), third = Frame(3, "none");
		static bool LookAlike(byte[]?[] a, byte[]?[] b) => PictureInBars.LookAlike(new(a), flipped: false, new(b));
		Assert.True(LookAlike([first, second, third], [first, second, third]));
		Assert.True(LookAlike([first, second, third], [first, null, null]));
		Assert.False(LookAlike([first, second, third], [second, third, first]));
		Assert.False(LookAlike([first, null, null], [null, second, third]));
	}

	/// <summary>Nearly all pairs in a library are different videos, and each one that passes here takes far longer to compare.</summary>
	[Fact]
	public void LookAlike_IsRareAmongDifferentVideos() {
		PictureInBars[] videos = Enumerable.Range(0, 200).Select(seed => new PictureInBars([Frame(seed, seed % 2 == 0 ? "upright" : "2.39:1")])).ToArray();
		int alike = 0;
		for (int i = 0; i < videos.Length; i++)
			for (int j = i + 1; j < videos.Length; j++)
				if (PictureInBars.LookAlike(videos[i], flipped: false, videos[j]))
					alike++;
		Assert.InRange(alike, 0, 20); // of 19,900
	}

	/// <summary>A file stays in memory from one scan to the next, which may sample other moments.</summary>
	[Fact]
	public void OtherFrames_HaveTheirOwnBars() {
		var entry = new FileEntry { compareGray = [Frame(1, "4:3")] };
		entry.FindBars();
		Assert.True(entry.compareHasBars && entry.comparePicture!.HasBars);
		entry.compareGray = [Frame(1, "none")];
		Assert.False(entry.compareHasBars);
		Assert.Null(entry.comparePicture);
	}

	static readonly string[] Methods = ["plain", "exact", "app", "pHash", "both"];

	static ScanEngine NewEngine(string method, int frames = 3) {
		DatabaseUtils.Database.Clear();
		var engine = new ScanEngine();
		engine.positionList.AddRange(ScanEngine.BuildSamplePositions(frames));
		Settings s = engine.Settings;
		s.ThumbnailCount = frames;
		s.Percent = method switch { "plain" => 96f, "exact" => 98f, _ => 92f };
		s.IgnoreBlackPixels = s.IgnoreWhitePixels = s.CompareHorizontallyFlipped = method == "app";
		s.UsePHashing = method == "pHash";
		s.CombineGrayscaleAndPHash = method == "both";
		s.IncludeImages = s.ScanAgainstEntireDatabase = s.IncludeNonExistingFiles = true;
		engine.ElapsedTimer.Start();
		return engine;
	}

	/// <param name="frames">One per sampled moment, null where the file cannot be read.</param>
	FileEntry Add(string name, params byte[]?[] frames) {
		var entry = new FileEntry {
			_Path = Path.Join(Path.GetTempPath(), "vdf-bars", name),
			Folder = Path.Join(Path.GetTempPath(), "vdf-bars"),
			FileSize = nextSize++, // distinct sizes: never treated as hard links
			invalid = false,
			IsImage = name.EndsWith(".jpg"),
			mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(100) },
		};
		var positions = ScanEngine.BuildSamplePositions(frames.Length);
		for (int i = 0; i < frames.Length; i++)
			entry.grayBytes[entry.IsImage ? 0 : entry.GetGrayBytesIndex(positions[i])] = frames[i];
		DatabaseUtils.Database.Add(entry);
		return entry;
	}

	/// <summary>A video with these bars and another picture at each sampled moment. Another <paramref name="film"/> has other pictures.</summary>
	FileEntry AddVideo(string name, int film, string bars) =>
		Add(name, Frame(10 * film, bars), Frame(10 * film + 1, bars), Frame(10 * film + 2, bars));

	static string[] Scan(ScanEngine engine) {
		engine.ScanForDuplicates();
		return engine.Duplicates.Select(d => Path.GetFileName(d.Path)).Order(StringComparer.Ordinal).ToArray();
	}

	[Theory]
	[InlineData("1.85:1", "none")]
	[InlineData("2.39:1", "none")]
	[InlineData("4:3", "none")]
	[InlineData("upright", "none")]
	[InlineData("all sides", "none")]
	[InlineData("uneven", "none")]
	[InlineData("2.39:1", "2.39:1")]
	[InlineData("2.39:1", "4:3")]
	[InlineData("upright", "2.39:1")]
	public void Copies_AreFound_WhateverTheirBars(string barsA, string barsB) => Assert.All(Methods, method => {
		var engine = NewEngine(method);
		AddVideo("a.mp4", 1, barsA);
		AddVideo("b.mp4", 1, barsB);
		AddVideo("other a.mp4", 2, barsA);
		AddVideo("other b.mp4", 3, barsB);
		Assert.Equal(["a.mp4", "b.mp4"], Scan(engine));
	});

	[Fact]
	public void Images_AreFoundAsWell() => Assert.All(Methods, method => {
		var engine = NewEngine(method);
		Add("bars.jpg", Frame(1, "4:3"));
		Add("clean.jpg", Frame(1, "none"));
		Add("other bars.jpg", Frame(2, "4:3"));
		Add("other.jpg", Frame(3, "none"));
		Assert.Equal(["bars.jpg", "clean.jpg"], Scan(engine));
	});

	/// <summary>Bars that are not equally wide change sides as well.</summary>
	[Fact]
	public void MirroredCopy_IsFound() {
		static byte[][] Uneven(float left, float right) => Enumerable.Range(10, 3).Select(seed => Frame(Shapes(seed), new(0, Side, left, right))).ToArray();
		var engine = NewEngine("app");
		Add("copy.mp4", Uneven(2, 25));
		Add("mirrored.mp4", Uneven(3, 30).Select(GrayBytesUtils.FlipGrayScale).ToArray());
		Assert.Equal(["copy.mp4", "mirrored.mp4"], Scan(engine));
		Assert.Contains(engine.Duplicates, d => d.Flags.HasFlag(DuplicateFlags.Flipped));

		engine.Settings.CompareHorizontallyFlipped = false;
		engine.Duplicates.Clear();
		Assert.Empty(Scan(engine));
	}

	/// <summary>In a picture without detail, most bits of the pHash are chance. It cannot tell a copy with bars from another video.</summary>
	[Fact]
	public void SoftPictures_AreFoundAsWell() {
		static byte[][] Soft(int film, string bars) => Enumerable.Range(10 * film, 3).Select(seed => {
			Picture shapes = Shapes(seed);
			return Frame((x, y) => shapes(0.4f + 0.2f * x, 0.4f + 0.2f * y), Areas[bars]);
		}).ToArray();
		static ulong PHash(byte[] frame) => PerceptualHash.ComputePHashFromGray32x32(frame);
		byte[][] clean = Soft(1, "none"), upright = Soft(1, "upright");
		PictureArea area = BlackBars.Find(upright);
		Assert.InRange(clean.Zip(upright, (a, b) => BitOperations.PopCount(PHash(a) ^ PHash(BlackBars.CutOff(b, area)))).Average(), 20, 40);

		foreach (string method in (string[])["plain", "app"]) {
			var engine = NewEngine(method);
			Add("clean.mp4", clean);
			Add("upright.mp4", upright);
			Add("other.mp4", Soft(2, "upright"));
			Assert.Equal(["clean.mp4", "upright.mp4"], Scan(engine));
		}
	}

	/// <summary>Whichever two of the copies are compared first, they end up in one group.</summary>
	[Fact]
	public void CopiesWithDifferentBars_AreOneGroup() => Assert.All(Methods, method => {
		var engine = NewEngine(method);
		string[] bars = ["1.85:1", "2.39:1", "4:3", "all sides", "none", "upright"];
		foreach (string b in bars)
			AddVideo(b.Replace(':', '-'), 1, b);
		Assert.Equal(bars.Length, Scan(engine).Length);
		Assert.Single(engine.Duplicates.Select(d => d.GroupId).Distinct());
	});

	[Fact]
	public void CopyThatCannotBeReadInPlaces_IsFound() => Assert.All(Methods, method => {
		var engine = NewEngine(method);
		AddVideo("whole.mp4", 1, "none");
		Add("cut.mp4", Frame(10, "upright"), Frame(11, "upright"), null);
		Assert.Equal(["cut.mp4", "whole.mp4"], Scan(engine));
	});

	/// <summary>Such copies are compared at the moments of the longer one. The shorter one has frames for both lengths.</summary>
	[Theory]
	[InlineData("upright", "none")]
	[InlineData("none", "upright")]
	public void CopiesOnBothSidesOfAFullSecond_AreFound(string barsOfShorter, string barsOfLonger) => Assert.All(Methods, method => {
		var engine = NewEngine(method, frames: 1);
		FileEntry shorter = Add("shorter.mp4", Frame(1, barsOfShorter)), longer = Add("longer.mp4", Frame(2, barsOfLonger));
		shorter.mediaInfo!.SetDuration(100.98);
		longer.mediaInfo!.SetDuration(101.02);
		double moment = longer.GetGrayBytesIndex(0.5f);
		longer.grayBytes[moment] = Frame(3, barsOfLonger);
		shorter.grayBytes[moment] = Frame(3, barsOfShorter);
		Assert.Equal(["longer.mp4", "shorter.mp4"], Scan(engine));
	});

	/// <summary>Two thirds of these frames are bars, which are equal in both files. That was enough for a match.</summary>
	[Fact]
	public void DifferentVideos_DoNotMatchByTheirBars() {
		byte[] Dim(int seed) => Frame(Shapes(seed, brightness: 80, contrast: 25), Areas["upright"]);
		byte[][] a = [Dim(1), Dim(2), Dim(3)], b = [Dim(4), Dim(5), Dim(6)];
		Assert.InRange(a.Zip(b, Difference).Average(), 0f, 0.035f);
		foreach (string method in (string[])["plain", "pHash", "both"]) {
			var engine = NewEngine(method);
			Add("a.mp4", a);
			Add("b.mp4", b);
			Assert.Empty(Scan(engine));
		}
	}

	/// <summary>The bars of copies that look alike count as before, or an altered copy would drop below the limit.</summary>
	[Fact]
	public void AlteredCopyWithTheSameBars_IsAsSimilarAsBefore() {
		byte[][] frames = [Frame(1, "upright"), Frame(2, "upright"), Frame(3, "upright")];
		byte[][] brighter = frames.Select(f => f.Select(p => (byte)(p <= GrayBytesUtils.BlackPixelLimit ? p : Math.Min(p + 20, 255))).ToArray()).ToArray();
		float expected = 1f - frames.Zip(brighter, Difference).Average();
		Assert.InRange(expected, 0.96f, 0.98f);
		var engine = NewEngine("plain");
		Add("a.mp4", frames);
		Add("b.mp4", brighter);
		Assert.Equal(["a.mp4", "b.mp4"], Scan(engine));
		Assert.All(engine.Duplicates, d => Assert.Equal(expected * 100f, d.Similarity, 0.1f));
	}

	/// <summary>Nothing but a gray wall, noise and a dark moment: such pictures have no shapes in common, however equal they are.</summary>
	[Theory]
	[InlineData("exact")]
	[InlineData("app")]
	public void PlainPicturesWithTheSameBars_StillMatch(string method) {
		var random = new Random(1);
		byte[] Wall(int brightness) => Frame((_, _) => brightness, Areas["upright"]).Select(p => p < brightness ? p : (byte)(p + random.Next(-3, 4))).ToArray();
		var engine = NewEngine(method);
		Add("a.mp4", Wall(120), Wall(120), Wall(20));
		Add("b.mp4", Wall(120), Wall(120), Wall(20));
		Assert.Equal(["a.mp4", "b.mp4"], Scan(engine));
	}

	/// <summary>Enlarged from a few pixels, a picture is so blurred that it would look like many others.</summary>
	[Fact]
	public void TinyPicture_IsNotEnlarged() {
		var engine = NewEngine("app");
		AddVideo("clean.mp4", 1, "none");
		AddVideo("tiny.mp4", 1, "tiny");
		Assert.Empty(Scan(engine));
	}

	/// <summary>With its bars, nearly all of the frame is black. As it is, it would match any dark video.</summary>
	[Fact]
	public void VideoThatIsDarkBecauseOfItsBars_MatchesByItsPictureOnly() {
		byte[][] Night(int seed, string bars) => [NightFrame(seed, bars), NightFrame(seed + 1, bars), NightFrame(seed + 2, bars)];
		byte[][] narrow = Night(1, "narrow"), other = Night(4, "none");
		Assert.All(narrow, frame => Assert.False(GrayBytesUtils.VerifyGrayScaleValues(frame)));
		Assert.InRange(narrow.Zip(other, Difference).Average(), 0f, 0.2f);
		var engine = NewEngine("plain");
		engine.Settings.Percent = 80f;
		Add("narrow.mp4", narrow);
		Add("other.mp4", other);
		Assert.Empty(Scan(engine));

		engine = NewEngine("plain");
		Add("narrow.mp4", narrow);
		Add("clean.mp4", Night(1, "none"));
		Assert.Equal(["clean.mp4", "narrow.mp4"], Scan(engine));
	}

	/// <summary>Earlier versions left such videos out of every scan. Their mark is taken back by the frames they stored.</summary>
	[Fact]
	public void MarkOfAnEarlierVersion_IsTakenBack_WhenOnlyTheBarsAreDark() {
		var engine = NewEngine("app");
		byte[] narrow = NightFrame(1, "narrow"), dark = Frame((_, _) => 5, PictureArea.Whole);
		FileEntry bars = Add("bars.mp4", narrow, null, narrow), black = Add("black.mp4", dark, dark, dark),
			image = Add("image.jpg", [null]), neverSampled = Add("empty.mp4", null, null, null), otherMoment = Add("other moment.mp4", dark, dark, dark);
		otherMoment.grayBytes[1] = Frame(1, "none"); // from a scan with another number of frames
		foreach (FileEntry entry in DatabaseUtils.Database)
			entry.Flags.Set(EntryFlags.TooDark);

		Assert.False(engine.InvalidEntry(bars, out _, out _));
		Assert.False(bars.IsTooDark);
		foreach (FileEntry entry in (FileEntry[])[black, image, neverSampled, otherMoment]) {
			Assert.True(engine.InvalidEntry(entry, out _, out string? reason));
			Assert.Equal("file is marked as too dark", reason);
			Assert.True(entry.IsTooDark);
		}
	}
}
