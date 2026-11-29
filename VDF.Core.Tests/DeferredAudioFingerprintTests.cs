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
// Audio fingerprints wait for the compare that follows a scan. A full duplicate only
// needs one if there is an eligible shorter clip it could contain.

using System.Collections.Concurrent;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.Core.Tests;

[Collection("DatabaseUtils")] // the partial pass reads the shared static database
public sealed class DeferredAudioFingerprintTests : IDisposable {

	readonly List<FileEntry> added = new();
	readonly string root = Path.Combine(Path.GetTempPath(), "vdf-deferred-" + Guid.NewGuid().ToString("N"));
	readonly Dictionary<string, uint[]?> audio = new(StringComparer.OrdinalIgnoreCase);
	readonly ConcurrentBag<string> extractedNames = new();

	public void Dispose() {
		foreach (var e in added)
			DatabaseUtils.Database.Remove(e);
		try { Directory.Delete(root, recursive: true); } catch { }
	}

	static readonly uint[] SourceFingerprint =
		{ 0x0F0F0F0F, 0x12345678, 0xA5A5A5A5, 0xDEADBEEF, 0xCAFEBABE, 0x11223344, 0x55667788, 0x99AABBCC, 0x0BADF00D, 0xFEEDFACE,
		  0x13579BDF, 0x2468ACE0, 0x0F1E2D3C, 0x4B5A6978, 0x8796A5B4, 0xC3D2E1F0, 0x10203040, 0x50607080, 0x90A0B0C0, 0xD0E0F000 };
	static readonly uint[] UnrelatedFingerprint = Enumerable.Range(1, 12).Select(i => (uint)i * 0x01010101u).ToArray();

	/// <param name="fingerprint">What decoding the file's audio yields; null = no audio stream.</param>
	FileEntry Add(string name, double seconds, uint[]? fingerprint, bool onDisk = true) {
		string folder = Directory.CreateDirectory(root).FullName;
		string path = Path.Combine(folder, name);
		if (onDisk)
			File.WriteAllBytes(path, new byte[] { 1 });
		var entry = new FileEntry {
			_Path = path,
			Folder = folder,
			FileSize = 1,
			invalid = false,
			IsImage = false,
			mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(seconds) },
		};
		audio[path] = fingerprint;
		DatabaseUtils.Database.Add(entry);
		added.Add(entry);
		return entry;
	}

	ScanEngine NewEngine(bool pending = true) {
		var engine = new ScanEngine();
		engine.Settings.EnablePartialClipDetection = true;
		engine.Settings.PartialClipRequireVisualMatch = false;
		engine.Settings.MaxDegreeOfParallelism = 1;
		engine.ElapsedTimer.Start();
		engine.deferredAudioPending = pending;
		engine.ExtractFingerprintForPartialPass = (entry, _, _) => {
			extractedNames.Add(Path.GetFileName(entry.Path));
			uint[]? fp = audio[entry.Path];
			if (fp == null) {
				entry.Flags.Set(EntryFlags.NoAudioTrack);
				entry.AudioFingerprint = Array.Empty<uint>();
			}
			else
				entry.AudioFingerprint = fp;
		};
		return engine;
	}

	static Guid Group(ScanEngine engine, params FileEntry[] members) {
		Guid id = Guid.NewGuid();
		foreach (var m in members)
			engine.Duplicates.Add(new DuplicateItem(m, 0f, id, DuplicateFlags.None));
		return id;
	}

	[Fact]
	public void GroupMembersWithDifferentSoundtracks_AreCheckedForTheClip() {
		var source = Add("a-source.mp4", 20, SourceFingerprint);
		var dubbed = Add("0-dubbed-copy.mp4", 20, UnrelatedFingerprint);
		var clip = Add("clip.mp4", 6, SourceFingerprint[5..11]);
		Add("unrelated.mp4", 12, UnrelatedFingerprint);
		var engine = NewEngine();
		var keyframes = new FakeKeyframes();
		engine.CreateKeyframeCoReader = () => keyframes;
		Guid group = Group(engine, source, dubbed);

		engine.ScanForPartialDuplicates();

		Assert.Equal(new[] { "0-dubbed-copy.mp4", "a-source.mp4", "clip.mp4", "unrelated.mp4" }, extractedNames.OrderBy(n => n));
		Assert.Equal(new[] { "0-dubbed-copy.mp4", "clip.mp4", "unrelated.mp4" }, keyframes.Sampled.OrderBy(n => n));
		Assert.Equal((4, 0), engine.LastDeferredFingerprintCounts);
		var clipResult = Assert.Single(engine.Duplicates, d => d.Path == clip.Path);
		Assert.Equal(group, clipResult.GroupId);
		Assert.Equal(TimeSpan.FromSeconds(5), clipResult.PartialClipOffset);
	}

	[Fact]
	public void GroupWithoutAnEligibleShorterClip_SkipsBothFullCopies() {
		var source = Add("a.mp4", 20, SourceFingerprint);
		var copy = Add("b.mp4", 20, SourceFingerprint);
		Add("similar-duration.mp4", 19, UnrelatedFingerprint);
		var engine = NewEngine();
		Group(engine, source, copy);

		engine.ScanForPartialDuplicates();

		Assert.Equal(new[] { "similar-duration.mp4" }, extractedNames);
		Assert.Equal((1, 2), engine.LastDeferredFingerprintCounts);
	}

	[Fact]
	public void MemberWithoutAudio_HandsTheRoleToTheNextMember() {
		var silentLongest = Add("a-source.mp4", 21, null);
		var copy = Add("b-source-copy.mp4", 20, SourceFingerprint);
		var clip = Add("clip.mp4", 6, SourceFingerprint[5..11]);
		var engine = NewEngine();
		Guid group = Group(engine, silentLongest, copy);

		engine.ScanForPartialDuplicates();

		Assert.Equal(new[] { "a-source.mp4", "b-source-copy.mp4", "clip.mp4" }, extractedNames.OrderBy(n => n));
		Assert.Equal(group, Assert.Single(engine.Duplicates, d => d.Path == clip.Path).GroupId);
	}

	[Fact]
	public void CachedSoundtrack_DoesNotHideAnotherMemberWithMatchingAudio() {
		var longerCopy = Add("a-longer-copy.mp4", 21, SourceFingerprint);
		var fingerprinted = Add("b-dubbed.mp4", 20, UnrelatedFingerprint);
		fingerprinted.AudioFingerprint = UnrelatedFingerprint;
		var clip = Add("clip.mp4", 6, SourceFingerprint[5..11]);
		clip.AudioFingerprint = SourceFingerprint[5..11];
		var engine = NewEngine();
		Guid group = Group(engine, longerCopy, fingerprinted);

		engine.ScanForPartialDuplicates();

		Assert.Equal(new[] { "a-longer-copy.mp4" }, extractedNames);
		Assert.Equal(group, Assert.Single(engine.Duplicates, d => d.Path == clip.Path).GroupId);
	}

	[Fact]
	public void CompareOnlyRun_DecodesNothing() {
		Add("source.mp4", 20, SourceFingerprint);
		Add("clip.mp4", 6, SourceFingerprint[5..11]);
		var engine = NewEngine(pending: false);

		engine.ScanForPartialDuplicates();

		Assert.Empty(extractedNames);
		Assert.Empty(engine.Duplicates);
	}

	[Fact]
	public void OfflineFiles_AreNotDecoded() {
		Add("source.mp4", 20, SourceFingerprint);
		Add("clip.mp4", 6, SourceFingerprint[5..11], onDisk: false);
		var engine = NewEngine();

		engine.ScanForPartialDuplicates();

		Assert.Equal(new[] { "source.mp4" }, extractedNames);
	}

	sealed class FakeKeyframes : ScanEngine.IKeyframeCoReader {
		public readonly ConcurrentBag<string> Sampled = new();
		public readonly HashSet<string> Cached = new(StringComparer.OrdinalIgnoreCase);
		public readonly ManualResetEventSlim KeyframeReadRunning = new();
		public bool Disposed;
		public bool NeedsSampling(FileEntry entry) => !Cached.Contains(Path.GetFileName(entry.Path));
		public void Sample(FileEntry entry) {
			Sampled.Add(Path.GetFileName(entry.Path));
			KeyframeReadRunning.Set();
		}
		public void TryCheckpoint() { }
		public void Dispose() => Disposed = true;
	}

	/// <summary>
	/// With the AI partial pass on, the keyframes of a file are read while its audio is: the
	/// audio extractor below only finishes once the keyframe read of the same file has started.
	/// </summary>
	[Fact]
	public void KeyframesAreReadAtTheSameTimeAsTheAudio() {
		var source = Add("source.mp4", 20, SourceFingerprint);
		Add("clip.mp4", 6, SourceFingerprint[5..11]);
		var engine = NewEngine();
		var fake = new FakeKeyframes();
		engine.CreateKeyframeCoReader = () => fake;
		var overlapped = new ConcurrentBag<bool>();
		var extract = engine.ExtractFingerprintForPartialPass;
		engine.ExtractFingerprintForPartialPass = (entry, ct, p) => {
			overlapped.Add(fake.KeyframeReadRunning.Wait(TimeSpan.FromSeconds(10)));
			fake.KeyframeReadRunning.Reset();
			extract(entry, ct, p);
		};

		engine.ScanForPartialDuplicates();

		Assert.Equal(new[] { "clip.mp4", "source.mp4" }, fake.Sampled.OrderBy(n => n));
		Assert.Equal(2, overlapped.Count);
		Assert.All(overlapped, Assert.True);
		Assert.Equal(2, engine.LastCoReadCount);
		Assert.True(fake.Disposed);
		Assert.NotNull(source.AudioFingerprint);
	}

	[Fact]
	public void CachedOrTooShortVideos_GetNoKeyframeRead() {
		Add("source.mp4", 20, SourceFingerprint);
		Add("clip.mp4", 6, SourceFingerprint[5..11]);
		Add("tiny.mp4", 2, UnrelatedFingerprint[..3]);
		var engine = NewEngine();
		var fake = new FakeKeyframes();
		fake.Cached.Add("source.mp4");
		engine.CreateKeyframeCoReader = () => fake;

		engine.ScanForPartialDuplicates();

		Assert.Equal(new[] { "clip.mp4" }, fake.Sampled);
		Assert.Equal(new[] { "clip.mp4", "source.mp4", "tiny.mp4" }, extractedNames.OrderBy(n => n));
	}

	/// <summary>Nothing to fingerprint: no keyframe reader, so no ONNX model load and no sidecar rewrite.</summary>
	[Fact]
	public void NothingToFingerprint_NeverCreatesTheKeyframeReader() {
		var source = Add("source.mp4", 20, SourceFingerprint);
		source.AudioFingerprint = SourceFingerprint;
		var engine = NewEngine();
		int created = 0;
		engine.CreateKeyframeCoReader = () => { created++; return new FakeKeyframes(); };

		engine.ScanForPartialDuplicates();

		Assert.Equal(0, created);
		Assert.Empty(extractedNames);
	}

	[Fact]
	public void WithoutAiPartial_NoKeyframeReaderIsCreated() {
		Add("source.mp4", 20, SourceFingerprint);
		var engine = NewEngine();
		engine.Settings.EnableAiPartialDetection = false;

		engine.ScanForPartialDuplicates(); // the default factory must not touch the AI components

		Assert.Equal(0, engine.LastCoReadCount);
		Assert.Equal(new[] { "source.mp4" }, extractedNames);
	}

	[Fact]
	public void PendingWorkIsConsumedOnce() {
		Add("source.mp4", 20, SourceFingerprint);
		var engine = NewEngine();

		engine.ScanForPartialDuplicates();

		Assert.False(engine.deferredAudioPending);
	}
}
