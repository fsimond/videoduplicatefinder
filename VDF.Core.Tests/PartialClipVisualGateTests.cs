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
// #908: a partial clip passed "visual confirmation" at 0% because none of the sample
// times fell inside the source, and that case meant "audio alone decides".
// #925: a clip whose first (longest) candidate source failed the visual gate was lost,
// although a later candidate source would have passed.

using VDF.Core.Utils;

namespace VDF.Core.Tests;

public class PartialClipVisualGateTests {
	static FileEntry Video(string name, double seconds, int fingerprintSeconds = 0) => new() {
		_Path = Path.Combine(Path.GetTempPath(), name),
		mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(seconds), Streams = Array.Empty<MediaInfo.StreamInfo>() },
		AudioFingerprint = fingerprintSeconds > 0 ? new uint[fingerprintSeconds] : null,
	};

	// ── #908: where the frames are sampled ──────────────────────────────

	[Fact]
	public void SampleTimes_StayInsideTheAudioMatchedWindow_WhenTheClipsAudioIsShorterThanItsVideo() {
		// The report's geometry: clip video 1656s, source 1898s, audio matched at 1840s.
		// Only a clip audio track of at most 58s can match there. Sampling at 25/50/75% of
		// the clip's VIDEO put all three samples past the end of the source.
		var times = ScanEngine.PartialClipVisualSampleTimes(sourceSec: 1898, clipSec: 1656, clipFingerprintSeconds: 50, offsetSec: 1840);

		Assert.Equal(3, times.Count);
		Assert.All(times, t => {
			Assert.InRange(t, 0, 50);
			Assert.True(1840 + t < 1898);
		});
	}

	[Fact]
	public void SampleTimes_AreEmpty_WhenNoVideoOverlapsTheMatch() {
		Assert.Empty(ScanEngine.PartialClipVisualSampleTimes(sourceSec: 100, clipSec: 50, clipFingerprintSeconds: 0, offsetSec: 100));
		Assert.Empty(ScanEngine.PartialClipVisualSampleTimes(sourceSec: 100, clipSec: 50, clipFingerprintSeconds: 0, offsetSec: 150));
	}

	[Fact]
	public void SampleTimes_UseTheWholeClip_WhenAudioAndVideoAgree() {
		var times = ScanEngine.PartialClipVisualSampleTimes(sourceSec: 600, clipSec: 120, clipFingerprintSeconds: 120, offsetSec: 60);
		Assert.Equal(new[] { 30.0, 60.0, 90.0 }, times);
	}

	[Fact]
	public void Verify_FailsAPairWhoseMatchedAudioHasNoVideoToCompare() {
		// Before the fix this returned true (and 0% similarity) without decoding anything.
		var engine = new ScanEngine();
		var source = Video("source.mp4", 100);
		var clip = Video("clip.mp4", 50);

		Assert.Equal(new(Pass: false, Similarity: 0f), engine.VerifyPartialClipVisually(source, clip, offsetSec: 100, compareFlipped: true));
	}

	static byte[] Gray(byte value) => Enumerable.Repeat(value, 32 * 32).ToArray();

	static ScanEngine.ClipCheck Compare(byte[]?[] source, byte[]?[] clip, bool usePHash = false, bool compareFlipped = false, bool mustLookAlike = false) =>
		ScanEngine.ComparePartialClipFrames(source, clip, usePHash, threshold: 0.85, compareFlipped, mustLookAlike);

	[Fact]
	public void Score_FailsWhenNoFramePairCouldBeDecoded() {
		// Before the fix every decode failing meant "audio alone decides" and the pair was
		// reported as visually confirmed.
		Assert.Equal(new(Pass: false, Similarity: 0f), Compare([null, null, null], [Gray(1), null, Gray(2)]));
	}

	[Fact]
	public void Score_UsesTheDecodedPairsOnly() {
		var frame = Gray(120);
		Assert.Equal(new(Pass: true, Similarity: 1f), Compare([frame, null], [frame, Gray(5)]));
	}

	[Fact]
	public void Verify_StillKeepsPairsWithUnknownDurations() {
		// Unchanged: without durations nothing can be placed, and the audio decides.
		var engine = new ScanEngine();
		var source = new FileEntry { _Path = Path.Combine(Path.GetTempPath(), "s.mp4") };
		var clip = new FileEntry { _Path = Path.Combine(Path.GetTempPath(), "c.mp4") };

		Assert.True(engine.VerifyPartialClipVisually(source, clip, 0, compareFlipped: false).Pass);
	}

	// ── Black bars, mirrored clips and other moments ────────────────────

	/// <summary>Three moments of a film. Another <paramref name="number"/> has other pictures.</summary>
	static byte[][] Film(int number, string bars = "none", float brightness = 128, float contrast = 60) =>
		Array.ConvertAll([1, 2, 3], moment => BlackBarsTests.Frame(BlackBarsTests.Shapes(10 * number + moment, brightness, contrast), BlackBarsTests.Areas[bars]));

	static byte[][] Mirror(byte[][] frames) => Array.ConvertAll(frames, GrayBytesUtils.FlipGrayScale);

	static double Similarity(byte[][] a, byte[][] b) => 1 - a.Zip(b, (x, y) => GrayBytesUtils.PercentageDifference(x, y)).Average();

	[Theory]
	[InlineData("none", "2.39:1")]
	[InlineData("none", "upright")]
	[InlineData("upright", "none")]
	[InlineData("2.39:1", "4:3")]
	public void ClipWithOtherBars_PassesByItsPictures(string barsOfSource, string barsOfClip) => Assert.All((bool[])[false, true], usePHash => {
		ScanEngine.ClipCheck check = Compare(Film(1, barsOfSource), Film(1, barsOfClip), usePHash);
		Assert.True(check is { Pass: true, WithoutBars: true, Flipped: false });
		Assert.InRange(check.Similarity, 0.9f, 1f);
		Assert.False(Compare(Film(1, barsOfSource), Film(2, barsOfClip), usePHash).Pass);
		// Between the bars, pictures of little contrast are similar enough whatever they show.
		Assert.False(Compare(Film(1, barsOfSource, contrast: 25), Film(2, barsOfClip, contrast: 25), usePHash).Pass);
	});

	/// <summary>Two thirds of such frames are bars, which are equal in any two videos. That was enough to pass.</summary>
	[Fact]
	public void ClipWithTheSameBars_PassesByItsPicturesToo() {
		byte[][] source = Film(1, "upright"), other = Film(2, "upright");
		Assert.InRange(Similarity(source, other), 0.85, 1);
		Assert.False(Compare(source, other).Pass);
		Assert.Equal(new(Pass: true, Similarity: 1f), Compare(source, source));
	}

	/// <summary>With its bars, such a clip is nearly black and would match any other dark scene.</summary>
	[Fact]
	public void DarkClipWithBars_PassesByItsPicturesOnly() {
		byte[][] source = Film(1, brightness: 38, contrast: 22), clip = Film(1, "narrow", brightness: 38, contrast: 22), other = Film(2, "narrow", brightness: 38, contrast: 22);
		Assert.InRange(Similarity(source, other), 0.85, 1);
		Assert.False(Compare(source, other).Pass);
		Assert.True(Compare(source, clip).Pass);
	}

	/// <summary>Only the pHash does not care how bright a copy is.</summary>
	[Fact]
	public void BrighterClip_PassesByItsPHash() {
		byte[][] source = Film(1, brightness: 100, contrast: 30), brighter = Film(1, brightness: 160, contrast: 30);
		Assert.False(Compare(source, brighter).Pass);
		Assert.True(Compare(source, brighter, usePHash: true).Pass);
	}

	[Theory]
	[InlineData("none")]
	[InlineData("uneven")]
	public void MirroredClip_PassesIfMirroredVideosAreCompared(string bars) => Assert.All((bool[])[false, true], usePHash => {
		byte[][] source = Film(1), clip = Film(1, bars), mirrored = Mirror(clip);
		Assert.False(Compare(source, mirrored, usePHash).Pass);
		Assert.True(Compare(source, mirrored, usePHash, compareFlipped: true) is { Pass: true, Flipped: true });
		Assert.True(Compare(source, clip, usePHash, compareFlipped: true) is { Pass: true, Flipped: false });
		Assert.False(Compare(source, Mirror(Film(2, bars)), usePHash, compareFlipped: true).Pass);
	});

	/// <summary>With little contrast, a mirrored clip is similar enough as it is. It still has to be marked as mirrored.</summary>
	[Fact]
	public void MirroredClip_IsRecognizedWhenItPassesAnyway() {
		byte[][] source = Film(1, contrast: 25), mirrored = Mirror(source);
		Assert.True(Compare(source, mirrored) is { Pass: true, Flipped: false });
		Assert.Equal(new(Pass: true, Similarity: 1f, Flipped: true), Compare(source, mirrored, compareFlipped: true));
	}

	/// <summary>Mirrored, someone in the middle of the picture looks nearly the same.</summary>
	[Fact]
	public void ClipWithNearlySymmetricalPictures_IsNotTakenForMirrored() {
		BlackBarsTests.Picture shapes = BlackBarsTests.Shapes(1);
		byte[][] film = [BlackBarsTests.Frame((x, y) => shapes(Math.Abs(x - 0.505f), y), PictureArea.Whole)];
		Assert.True(Compare(film, Mirror(film)).Pass);
		Assert.True(PictureInBars.LookAlike(new(film), flipped: true, new(film)));
		Assert.Equal(new(Pass: true, Similarity: 1f), Compare(film, film, compareFlipped: true));
	}

	/// <summary>Pictures of little contrast are 85% equal more often than not. Mirrored as well, they would have a second chance.</summary>
	[Fact]
	public void ClipOfAnotherFilm_HasNoSecondChanceMirrored() {
		byte[][][] films = Enumerable.Range(1, 40).Select(number => Film(number, contrast: 36)).ToArray();
		int equalEnough = 0;
		for (int i = 0; i < films.Length; i++)
			for (int j = 0; j < films.Length; j++) {
				if (i == j || Compare(films[i], films[j]).Pass)
					continue;
				if (Similarity(films[i], Mirror(films[j])) >= 0.85)
					equalEnough++;
				Assert.False(Compare(films[i], films[j], compareFlipped: true).Pass);
			}
		Assert.InRange(equalEnough, 20, 1000);
	}

	/// <summary>The same goes for a look at another moment of the source.</summary>
	[Fact]
	public void LookAtAnotherMoment_NeedsPicturesThatLookAlike() {
		byte[][] source = Film(1, contrast: 25), other = Film(2, contrast: 25);
		Assert.InRange(Similarity(source, other), 0.85, 1);
		Assert.False(Compare(source, other, mustLookAlike: true).Pass);
		Assert.True(Compare(source, source, mustLookAlike: true).Pass);
		Assert.True(Compare(source, Mirror(source), compareFlipped: true, mustLookAlike: true).Pass);
	}

	/// <summary>Such a look reads three more frames of the source, so it is not for pictures that have nothing to do with it.</summary>
	[Fact]
	public void OnlyClipsThatResembleTheSource_AreWorthALookAtAnotherMoment() {
		byte[][] Panned(int film) => Array.ConvertAll([1, 2, 3], moment => {
			BlackBarsTests.Picture shapes = BlackBarsTests.Shapes(10 * film + moment);
			return BlackBarsTests.Frame((x, y) => shapes(x + 0.12f, y), PictureArea.Whole);
		});
		int[] films = Enumerable.Range(1, 40).ToArray();
		int CountWorth(Func<int, byte[][]> getClip, bool compareFlipped = false) =>
			films.Count(film => Compare(Film(film), getClip(film), compareFlipped: compareFlipped) is { Pass: false, MayBeMomentsApart: true });
		Assert.InRange(films.Count(film => Compare(Film(film), Panned(film)).Pass), 0, 5);
		Assert.InRange(CountWorth(Panned), 35, 40);
		Assert.InRange(CountWorth(film => Mirror(Panned(film)), compareFlipped: true), 35, 40);
		Assert.InRange(CountWorth(film => Film(film + 1)), 0, 20);
	}

	// ── #925: a rejected first candidate hands the clip to the next one ──

	static readonly List<FileEntry> Videos = new() {
		Video("wrong_longer_source.mp4", 3000),
		Video("correct_source.mp4", 2000),
		Video("clip.mp4", 300),
		Video("other_clip.mp4", 200),
	};

	[Fact]
	public void ClipRejectedByItsFirstSource_IsGivenToTheNextCandidate() {
		var engine = new ScanEngine();
		var matches = new[] {
			(sourceIdx: 0, clipIdx: 2, sim: 0.95f, offsetSec: 10d),
			(sourceIdx: 1, clipIdx: 2, sim: 0.92f, offsetSec: 0d),
		};

		var assignments = engine.AssignAndVerifyPartialClips(Videos, matches,
			(source, _, _) => source == Videos[1] ? (true, 0.9f) : (false, 0.53f));

		var only = Assert.Single(assignments);
		Assert.Equal(1, only.sourceIdx);
		Assert.Equal(2, only.clipIdx);
		Assert.Equal(0, only.offsetSec);
	}

	[Fact]
	public void EveryPairIsVerifiedAtMostOnce_AndPassingPairsKeepTheirGroup() {
		var engine = new ScanEngine();
		var matches = new[] {
			(sourceIdx: 0, clipIdx: 2, sim: 0.95f, offsetSec: 10d),
			(sourceIdx: 0, clipIdx: 3, sim: 0.95f, offsetSec: 20d),
			(sourceIdx: 1, clipIdx: 2, sim: 0.92f, offsetSec: 0d),
		};
		var verified = new List<(FileEntry, FileEntry)>();

		var assignments = engine.AssignAndVerifyPartialClips(Videos, matches, (source, clip, _) => {
			lock (verified)
				verified.Add((source, clip));
			return (!(source == Videos[0] && clip == Videos[2]), 0f);
		});

		Assert.Equal(3, verified.Count);
		Assert.Equal(verified.Count, verified.Distinct().Count());
		Assert.Equal(new[] { (0, 3), (1, 2) }, assignments.Select(a => (a.sourceIdx, a.clipIdx)).OrderBy(p => p).ToArray());
		// Source 0 keeps clip 3, source 1 gets clip 2: two groups, not one.
		Assert.Equal(2, assignments.Select(a => a.groupId).Distinct().Count());
	}

	[Fact]
	public void ClipFailingEveryCandidate_IsDropped() {
		var engine = new ScanEngine();
		var matches = new[] {
			(sourceIdx: 0, clipIdx: 2, sim: 0.95f, offsetSec: 10d),
			(sourceIdx: 1, clipIdx: 2, sim: 0.92f, offsetSec: 0d),
		};
		int calls = 0;

		var assignments = engine.AssignAndVerifyPartialClips(Videos, matches, (_, _, _) => {
			Interlocked.Increment(ref calls);
			return (false, 0f);
		});

		Assert.Empty(assignments);
		Assert.Equal(2, calls);
	}
}
