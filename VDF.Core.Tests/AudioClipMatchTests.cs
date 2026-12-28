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
using System.Collections.Concurrent;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.Core.Tests;

/// <summary>
/// The share of equal fingerprint bits says little about short, steady or silent audio: two
/// recordings of similar noise agree at 80% and more. A match also has to stand out from that.
/// </summary>
[Collection("DatabaseUtils")] // ScanForPartialDuplicates reads the shared static database
public class AudioClipMatchTests : IDisposable {
	const float Threshold = 0.8f;
	const uint Hiss = 0x3719F326; // what the noise of an old optical sound track looks like

	readonly List<FileEntry> added = new();
	readonly ConcurrentQueue<string> reads = new();
	readonly string folder = Path.Combine(Path.GetTempPath(), "vdf-chance-" + Guid.NewGuid().ToString("N"));
	readonly Random random = new(22);

	public void Dispose() {
		foreach (var e in added)
			DatabaseUtils.Database.Remove(e);
	}

	/// <summary>Seconds that all sound different.</summary>
	uint[] Lively(int seconds) => Enumerable.Range(0, seconds).Select(_ => (uint)random.NextInt64(1L << 32)).ToArray();

	/// <summary>Seconds of the same noise: about two of their 32 bits change from one to the next.</summary>
	uint[] Steady(int seconds) => Enumerable.Range(0, seconds).Select(_ => Flip(Hiss, 2)).ToArray();

	uint Flip(uint block, int bits) {
		for (int i = 0; i < bits; i++)
			block ^= 1u << random.Next(32);
		return block;
	}

	/// <summary>The same seconds after re-encoding, with some bits of each changed.</summary>
	uint[] Reencoded(IEnumerable<uint> blocks, int bits) => blocks.Select(b => Flip(b, bits)).ToArray();

	[Fact]
	public void SameAudio_GoesAllTheWayFromChanceToIdentical() {
		uint[] source = Lively(60);
		var match = AudioClipMatch.Find(source[20..30], source);

		Assert.Equal(1f, match.Similarity);
		Assert.Equal(20, match.OffsetSec);
		Assert.Equal(1f, match.AboveChance);
		Assert.InRange(match.BitsAboveChance, 110, 170); // about half of 320 bits
		Assert.True(match.IsConvincing(Threshold));
	}

	[Fact]
	public void ReencodedAudio_IsConvincing() {
		uint[] source = Lively(60);
		var match = AudioClipMatch.Find(Reencoded(source[20..30], 4), source);

		Assert.InRange(match.Similarity, 0.85f, 0.95f);
		Assert.InRange(match.AboveChance, 0.7f, 0.9f);
		Assert.True(match.IsConvincing(Threshold));
		Assert.False(match.IsConvincing(0.96f)); // the user's threshold counts first
	}

	[Fact]
	public void UnrelatedAudio_IsAtChance() {
		uint[] clip = Lively(200), other = Lively(200);
		var (share, _) = AudioClipMatch.CompareToChance(clip, other);
		Assert.InRange(share, -0.1f, 0.1f);
	}

	[Theory]
	[InlineData(3)]
	[InlineData(10)]
	[InlineData(60)]
	public void TwoRecordingsOfSteadyNoise_AreSimilarButNotConvincing(int seconds) {
		for (int i = 0; i < 200; i++) {
			var match = AudioClipMatch.Find(Steady(seconds), Steady(100));
			Assert.True(match.Similarity >= Threshold, $"similarity {match.Similarity}");
			Assert.False(match.IsConvincing(Threshold), $"{match}");
		}
	}

	[Fact]
	public void ASteadyTone_HoldsNothingToCompare() {
		uint[] tone = Enumerable.Repeat(0x0F0F0F0Fu, 20).ToArray();
		var match = AudioClipMatch.Find(tone[..8], tone);

		Assert.Equal(1f, match.Similarity);
		Assert.Equal(0f, match.AboveChance);
		Assert.Equal(0f, match.BitsAboveChance);
		Assert.False(match.IsConvincing(Threshold));
		Assert.False(match.IsConvincing(0f)); // not even without a threshold: there is nothing to go by
	}

	/// <summary>
	/// Different sounds at the same moment of a long silence: 90% of all bits are equal, and with the
	/// silence counted the common pauses would look like something the two share.
	/// </summary>
	[Fact]
	public void SecondsInWhichBothAreSilent_DoNotCount() {
		uint[] clip = new uint[30], source = new uint[60];
		Lively(6).CopyTo(clip, 9);
		Lively(6).CopyTo(source, 29);
		var match = AudioClipMatch.Find(clip, source);

		Assert.Equal(20, match.OffsetSec);
		Assert.True(match.Similarity >= 0.85f);
		Assert.InRange(match.AboveChance, -0.25f, 0.25f);
		Assert.False(match.IsConvincing(Threshold));
	}

	[Fact]
	public void SecondsInWhichOnlyOneIsSilent_CountAsDifferent() {
		uint[] clip = Lively(20), source = (uint[])clip.Clone();
		Array.Clear(source, 0, 10);
		var (share, _) = AudioClipMatch.CompareToChance(clip, source);
		Assert.InRange(share, 0.4f, 0.6f);
	}

	[Fact]
	public void MostlySilentClip_IsStillRecognizedByItsSound() {
		uint[] source = new uint[60];
		Lively(5).CopyTo(source, 30);
		var match = AudioClipMatch.Find(Reencoded(source[25..40], 0), source);

		Assert.Equal(25, match.OffsetSec);
		Assert.True(match.IsConvincing(Threshold));
	}

	[Fact]
	public void MatchThatRestsOnAHandfulOfBits_IsNotConvincing() {
		// Three seconds that differ in two bits only: identical, yet any steady sound has such seconds.
		uint[] clip = { Hiss, Hiss ^ 1u, Hiss ^ 2u };
		var match = AudioClipMatch.Find(clip, new[] { Hiss, Hiss ^ 1u, Hiss ^ 2u, Hiss });

		Assert.Equal(1f, match.AboveChance);
		Assert.InRange(match.BitsAboveChance, 0.1f, AudioClipMatch.MinBitsAboveChance - 0.1f);
		Assert.False(match.IsConvincing(Threshold));
	}

	[Theory]
	[InlineData(0.95f, 0.5f)]
	[InlineData(0.8f, 0.5f)]
	[InlineData(0.75f, 0.375f)]
	[InlineData(0.7f, 0.25f)]
	[InlineData(0.6f, 0f)]
	[InlineData(0.5f, 0f)]
	public void ALowerThreshold_AsksForAWeakerMatch(float threshold, float required) =>
		Assert.Equal(required, AudioClipMatch.RequiredAboveChance(threshold), 0.001f);

	[Fact]
	public void PlaceBelowTheMinimum_IsNoMatch() {
		uint[] source = Lively(30);
		Assert.Equal(default, AudioClipMatch.Find(Reencoded(source[5..15], 12), source, 0.8f));
	}

	FileEntry Add(string name, uint[] fingerprint) {
		var entry = new FileEntry {
			_Path = Path.Combine(folder, name),
			Folder = folder,
			FileSize = 1,
			invalid = false,
			AudioFingerprint = fingerprint,
			mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(fingerprint.Length) },
		};
		DatabaseUtils.Database.Add(entry);
		added.Add(entry);
		return entry;
	}

	ScanEngine Scan(Func<FileEntry, uint[][]?>? read = null) {
		var engine = new ScanEngine();
		engine.Settings.EnablePartialClipDetection = true;
		engine.Settings.PartialClipSimilarityThreshold = Threshold;
		engine.Settings.PartialClipRequireVisualMatch = false; // no frame decoding in this test
		engine.extractShiftedFingerprints = (entry, _) => {
			reads.Enqueue(Path.GetFileName(entry.Path));
			return read?.Invoke(entry);
		};
		engine.ElapsedTimer.Start();
		engine.ScanForPartialDuplicates();
		return engine;
	}

	/// <summary>
	/// A clip is kept with the longest source that contains it, so a chance match in a longer
	/// recording used to take it away from the video it was really cut from.
	/// </summary>
	[Fact]
	public void SteadyRecordings_AreNotReported_AndDoNotTakeARealClip() {
		uint[] real = Steady(20).Concat(Lively(20)).ToArray();
		Add("noise-100s.mp4", Steady(100));
		Add("noise-60s.mp4", Steady(60));
		Add("noise-30s.mp4", Steady(30));
		var source = Add("source.mp4", real);
		var clip = Add("clip.mp4", Reencoded(real[10..24], 1)); // ten seconds of noise, then sound

		var found = Scan().Duplicates;

		Assert.Equal(new[] { clip.Path, source.Path }.Order(), found.Select(d => d.Path).Order());
		Assert.Equal(10, found.Single(d => d.Path == clip.Path).PartialClipOffset.TotalSeconds);
	}

	/// <summary>
	/// Twenty seconds of steady noise with four seconds of sound in them, cut half a second off the
	/// source's blocks: the noise lifts the match over the threshold, the sound does not fit yet.
	/// </summary>
	(uint[] Source, uint[] Clip) NoiseWithSomeSound() {
		uint[] source = Steady(60), clip = Steady(20);
		for (int i = 10; i < 14; i++) {
			source[20 + i] = Lively(1)[0];
			clip[i] = Flip(source[20 + i], 12);
		}
		var first = AudioClipMatch.Find(clip, source);
		Assert.Equal(20, first.OffsetSec);
		Assert.True(first.Similarity >= Threshold, $"{first}");
		Assert.InRange(first.AboveChance, 0.15f, 0.45f);
		return (source, clip);
	}

	[Fact]
	public void ClipAboveTheThreshold_ButTooCloseToChance_IsComparedAgainAtSubSecondOffsets() {
		var (source, cut) = NoiseWithSomeSound();
		Add("source.mp4", source);
		var clip = Add("clip.mp4", cut);
		uint[][] shifted = Enumerable.Range(0, 7).Select(_ => Steady(19)).ToArray();
		shifted[3] = Reencoded(source[21..40], 1); // index 3 = 4/8 of a second
		var found = Scan(_ => shifted).Duplicates;

		Assert.Equal("clip.mp4", Assert.Single(reads));
		Assert.Equal(20.5, found.Single(d => d.Path == clip.Path).PartialClipOffset.TotalSeconds, 6);
	}

	/// <summary>Reading the audio of a long recording again for a match at chance level would be wasted.</summary>
	[Fact]
	public void MatchAtChanceLevel_IsNotReadAgain() {
		Add("silent-film-1.mp4", Steady(300));
		Add("silent-film-2.mp4", Steady(200));
		uint[] pauses = new uint[60];
		Lively(1).CopyTo(pauses, 30);
		Add("pauses-1.mp4", pauses);
		Add("pauses-2.mp4", Lively(1).Concat(new uint[39]).ToArray());

		Assert.Empty(Scan().Duplicates);
		Assert.Empty(reads);
	}

	[Fact]
	public void UnconvincingClip_ThatCannotBeReadAgain_IsNotReported() {
		var (source, cut) = NoiseWithSomeSound();
		Add("source.mp4", source);
		Add("clip.mp4", cut);

		Assert.Empty(Scan(_ => null).Duplicates);
		Assert.Single(reads);
	}

	[Fact]
	public void SecondLook_ThatOnlyFindsMoreOfTheSameNoise_IsNotReported() {
		var (source, cut) = NoiseWithSomeSound();
		Add("source.mp4", source);
		Add("clip.mp4", cut);
		uint[][] shifted = Enumerable.Range(0, 7).Select(_ => Steady(19)).ToArray();
		Assert.True(ScanEngine.CompareShiftedFingerprints(shifted, source).Similarity >= Threshold);

		Assert.Empty(Scan(_ => shifted).Duplicates);
		Assert.Single(reads);
	}

	/// <summary>The scan takes the second look at its word, and so must the test of a single pair.</summary>
	[Fact]
	public void ConvincingSecondLook_Counts_EvenWithASlightlyLowerSimilarity() {
		var (noise, cut) = NoiseWithSomeSound();
		uint[] source = noise.Concat(Lively(30)).ToArray();
		uint[][] shifted = Enumerable.Range(0, 7).Select(_ => Lively(19)).ToArray();
		shifted[3] = Reencoded(source[66..85], 6);
		var first = AudioClipMatch.Find(cut, source);
		var second = ScanEngine.CompareShiftedFingerprints(shifted, source);
		Assert.InRange(second.Similarity, Threshold, first.Similarity - 0.001f);

		var longer = Add("source.mp4", source);
		var clip = Add("clip.mp4", cut);
		var engine = Scan(_ => shifted);
		Assert.Equal(65.5, engine.Duplicates.Single(d => d.Path == clip.Path).PartialClipOffset.TotalSeconds, 6);

		var report = new System.Text.StringBuilder();
		Assert.True(engine.TestPartialClipPair(report, longer, clip, new(), new(), s => s.ToString("P1"), s => $"{s}s"), report.ToString());
	}
}
