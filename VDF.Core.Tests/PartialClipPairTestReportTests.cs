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
using System.Text;

namespace VDF.Core.Tests;

/// <summary>
/// #935: the file pair test reported "Best audio match: 0.0% at offset 0.0s" for every pair
/// below the threshold, because it compared with the scan's early exit.
/// </summary>
public class PartialClipPairTestReportTests {
	const int ClipSeconds = 20;
	const int ClipOffset = 7;

	static FileEntry Video(string name, uint[] fingerprint) => new() {
		_Path = Path.Combine(Path.GetTempPath(), name),
		mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(fingerprint.Length), Streams = Array.Empty<MediaInfo.StreamInfo>() },
		AudioFingerprint = fingerprint,
	};

	/// <summary>A clip found at 7s in the source, with <paramref name="wrongBits"/> of every 32 bits flipped.</summary>
	static (bool Detected, string Report, List<string> Failures, List<string> Hints) Test(
		int wrongBits, Func<uint[], uint[][]?>? read = null) {
		var random = new Random(935);
		uint[] source = Enumerable.Range(0, 60).Select(_ => (uint)random.NextInt64(1L << 32)).ToArray();
		uint mask = (uint)((1L << wrongBits) - 1);
		uint[] clip = source.Skip(ClipOffset).Take(ClipSeconds).Select(block => block ^ mask).ToArray();
		return Test(source, clip, read);
	}

	static (bool Detected, string Report, List<string> Failures, List<string> Hints) Test(
		uint[] source, uint[] clip, Func<uint[], uint[][]?>? read) {
		var engine = new ScanEngine();
		engine.Settings.PartialClipSimilarityThreshold = 0.8;
		engine.Settings.PartialClipRequireVisualMatch = false;
		engine.extractShiftedFingerprints = (_, _) => read?.Invoke(source);
		var report = new StringBuilder();
		List<string> failures = new(), hints = new();
		bool detected = engine.TestPartialClipPair(report, Video("source.mp4", source), Video("clip.mp4", clip), failures, hints,
			similarity => (similarity * 100f).ToString("0.0#", CultureInfo.InvariantCulture) + "%",
			seconds => seconds.ToString("0.0##", CultureInfo.InvariantCulture) + "s");
		return (detected, report.ToString(), failures, hints);
	}

	[Fact]
	public void PairBelowTheThreshold_ReportsItsRealScoreAndOffset() {
		var (detected, report, failures, hints) = Test(wrongBits: 8);

		Assert.False(detected);
		Assert.Contains("Best audio match: 75.0% at offset 7.0s", report);
		Assert.Contains("75.0%", Assert.Single(failures));
		Assert.Contains("below 75.0%", Assert.Single(hints));
		Assert.Contains("could not be read again", report);
	}

	[Fact]
	public void PairThatMatchesAtASubSecondOffset_PassesLikeInAScan() {
		var (detected, report, failures, hints) = Test(wrongBits: 8, source => {
			uint[][] shifted = Enumerable.Range(0, 7).Select(_ => new uint[ClipSeconds - 1]).ToArray();
			shifted[3] = source.Skip(ClipOffset + 1).Take(ClipSeconds - 1).ToArray();
			return shifted;
		});

		Assert.True(detected);
		Assert.Contains("Best audio match: 75.0% at offset 7.0s", report);
		Assert.Contains("Best audio match at a sub-second offset: 100.0% at offset 7.5s", report);
		Assert.Contains("PASS", report);
		Assert.Empty(failures);
		Assert.Empty(hints);
	}

	[Fact]
	public void ScoreThatUnrelatedAudioReachesToo_GetsNoAdviceToLowerTheThreshold() {
		var (detected, report, _, hints) = Test(wrongBits: 12);

		Assert.False(detected);
		Assert.Contains("Best audio match: 62.5% at offset 7.0s", report);
		Assert.Empty(hints);
	}

	[Fact]
	public void PairAboveTheThreshold_StillPasses() {
		var (detected, report, failures, hints) = Test(wrongBits: 4);

		Assert.True(detected);
		Assert.Contains("Best audio match: 87.5% at offset 7.0s", report);
		Assert.DoesNotContain("Not convincing yet", report);
		Assert.Contains("identical — required: at least 50%", report);
		Assert.Contains("PASS", report);
		Assert.Empty(failures);
		Assert.Empty(hints);
	}

	/// <summary>Two recordings of steady noise are 94% alike, which says nothing: the test has to explain that.</summary>
	[Fact]
	public void MatchThatChanceExplains_FailsAndSaysSo() {
		const uint hiss = 0x3719F326;
		uint[] source = Enumerable.Range(0, 60).Select(i => hiss ^ 1u << i % 7).ToArray();
		uint[] clip = Enumerable.Range(0, ClipSeconds).Select(i => hiss ^ 1u << 20 + i % 5).ToArray();

		var (detected, report, failures, hints) = Test(source, clip, _ => null);

		Assert.False(detected);
		Assert.Contains("Best audio match: 93.75% at offset 0.0s", report);
		Assert.Contains("Compared with chance: 0.0% of the way", report);
		Assert.Contains("FAIL — the audio is hardly more alike than two unrelated recordings can be", report);
		Assert.DoesNotContain("PASS", report);
		Assert.Contains("may be chance", Assert.Single(failures));
		Assert.Empty(hints); // a lower threshold would not help
	}

	[Fact]
	public void PairBelowTheThreshold_ThatALowerOneWouldNotCatchEither_GetsNoAdviceToLowerIt() {
		const uint hiss = 0x3719F326;
		uint[] source = Enumerable.Range(0, 60).Select(i => hiss ^ 1u << i % 7).ToArray();
		uint[] clip = Enumerable.Range(0, ClipSeconds).Select(i => hiss ^ 0x7E000000u ^ 1u << 20 + i % 5).ToArray();

		var (detected, report, failures, hints) = Test(source, clip, _ => null);

		Assert.False(detected);
		Assert.Contains("Best audio match: 75.0% at offset 0.0s", report);
		Assert.Contains("75.0%", Assert.Single(failures));
		Assert.Empty(hints);
	}

	[Fact]
	public void MatchThatRestsOnTooFewBits_SaysHowMany() {
		uint[] source = { 7, 5, 6, 7, 7, 7, 7, 7, 7, 7 };

		var (detected, report, failures, _) = Test(source, new uint[] { 5, 6, 7 }, _ => null);

		Assert.False(detected);
		Assert.Contains("Compared with chance: 100.0% of the way", report);
		Assert.Contains("rests on 2.7 bits of the fingerprint — required: at least 5", report);
		Assert.Contains("may be chance", Assert.Single(failures));
	}
}
