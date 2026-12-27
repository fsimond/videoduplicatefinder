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
using System.Diagnostics;
using VDF.Core;
using VDF.Core.FFTools;
using VDF.Core.FFTools.DecodeWorker;
using VDF.Core.Utils;
using VDF.IntegrationTests.Fixtures;

namespace VDF.IntegrationTests.FFTools;

/// <summary>
/// A clip of 2.92 s and its copy of 3.04 s count as 2 and 3 whole seconds, so their samples were
/// taken at 1 s and 1.5 s. The shorter one now has a sample at 1.5 s as well, whichever way frames
/// are decoded, and a scan finds the pair with it.
/// </summary>
[Collection("Ffmpeg")]
public sealed class NextFullSecondSamplingTests : IDisposable {
	public enum Decoding { Process, Native, Worker }

	readonly FfmpegFixture _fixture;
	readonly FfmpegStaticStateGuard _guard = new();
	readonly string _dir = Directory.CreateTempSubdirectory("vdf-next-second").FullName;
	DecodeWorkerPool? _pool;

	public NextFullSecondSamplingTests(FfmpegFixture fixture) => _fixture = fixture;

	public void Dispose() {
		_pool?.Dispose();
		_guard.Dispose();
		// In memory only: the entries outlive the engine and would be part of the next test's scan.
		DatabaseUtils.Database.Clear();
		DatabaseUtils.CustomDatabaseFolder = null;
		DatabaseUtils.InvalidateDatabaseFolder();
		try { Directory.Delete(_dir, true); } catch { /* best effort */ }
	}

	void Use(Decoding decoding) {
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		Skip.If(decoding != Decoding.Process && !_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		FfmpegEngine.CustomFFArguments = string.Empty;
		FfmpegEngine.UseNativeBinding = decoding == Decoding.Native;
		FfmpegEngine.DecodeWorkers = null;
		if (decoding == Decoding.Worker) {
			string? cli = DecodeWorkerTests.FindCli();
			Skip.If(cli == null, "vdf-cli build not found next to the test project");
			DecodeWorkerPool.ConfigureLauncher(cli);
			FfmpegEngine.DecodeWorkers = _pool = new DecodeWorkerPool();
		}
	}

	/// <summary>Stripes that move so fast that the picture is another one half a second later.</summary>
	string MakeClip(string name, string seconds, string? folder = null, string brightUntil = "99") {
		string path = Path.Combine(folder ?? _dir, name);
		var psi = new ProcessStartInfo(FfmpegEngine.FFmpegPath) { RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
		foreach (string arg in new[] { "-hide_banner", "-loglevel", "error", "-y",
			"-f", "lavfi", "-i", $"color=c=gray:s=160x90:r=25:d={seconds},geq=lum='if(lt(T,{brightUntil}),128+110*sin(6.2832*(3*X/W+1.7*T)),16)':cb=128:cr=128",
			"-c:v", "libx264", "-preset", "ultrafast", "-crf", "18", "-pix_fmt", "yuv420p", path })
			psi.ArgumentList.Add(arg);
		using var process = Process.Start(psi)!;
		string error = process.StandardError.ReadToEnd();
		process.WaitForExit();
		Assert.True(process.ExitCode == 0, error);
		return path;
	}

	/// <summary>Probes and samples a new file the way the scan does.</summary>
	static FileEntry Sample(string path, List<float> positions) {
		var entry = new FileEntry(path);
		VDF.Core.FFTools.FFmpegNative.VideoStreamDecoder? decoder = null;
		WorkerSampleResult? prefetched = null;
		MediaInfo? info;
		if (FfmpegEngine.DecodeWorkers != null) {
			prefetched = FfmpegEngine.ProbeAndSampleInWorker(entry, positions, 0, null, false, out bool crashed);
			Assert.False(crashed);
			info = prefetched?.MediaInfo;
		}
		else if (FfmpegEngine.UseNativeBinding)
			decoder = FfmpegEngine.OpenNativeForProbe(path, false, out info);
		else
			info = FFProbeEngine.GetMediaInfo(path, false);
		Assert.NotNull(info);
		entry.mediaInfo = info;
		Assert.True(FfmpegEngine.GetGrayBytesFromVideo(entry, positions, 0, false, openDecoder: decoder, prefetched: prefetched));
		return entry;
	}

	static float Similarity(byte[]? a, byte[]? b) => 1f - GrayBytesUtils.PercentageDifference(a!, b!);

	[SkippableTheory]
	[InlineData(Decoding.Process)]
	[InlineData(Decoding.Native)]
	[InlineData(Decoding.Worker)]
	public void ShorterCopy_IsAlsoSampledWhereTheLongerOneIs(Decoding decoding) {
		Use(decoding);
		var positions = ScanEngine.BuildSamplePositions(1);

		FileEntry shorter = Sample(MakeClip("shorter.mp4", "2.92"), positions);
		FileEntry longer = Sample(MakeClip("longer.mp4", "3.04"), positions);

		Assert.Equal(TimeSpan.FromSeconds(2.92), shorter.mediaInfo!.ExactDuration);
		Assert.Equal([1.0, 1.5], shorter.grayBytes.Keys.Order());
		Assert.Equal([1.0, 1.5], shorter.PHashes.Keys.Order());
		Assert.Equal([1.5], longer.grayBytes.Keys);
		Assert.InRange(Similarity(shorter.grayBytes[1.0], longer.grayBytes[1.5]), 0f, 0.8f);
		Assert.InRange(Similarity(shorter.grayBytes[1.5], longer.grayBytes[1.5]), 0.98f, 1f);
		Assert.False(FfmpegEngine.NeedsVideoSampling(shorter, positions, 0, null));
	}

	/// <summary>
	/// The last of nine positions for 2 s lies at 1.8 s, behind the last frame of a 1.8 s clip. That
	/// costs this one sample, not the file, and is no reason to warn or to try again.
	/// </summary>
	[SkippableTheory]
	[InlineData(Decoding.Process)]
	[InlineData(Decoding.Native)]
	[InlineData(Decoding.Worker)]
	public void ExtraSampleBehindTheLastFrame_CostsNothingElse(Decoding decoding) {
		Use(decoding);
		var positions = ScanEngine.BuildSamplePositions(9);
		string path = MakeClip("short.mp4", "1.8");
		var messages = new List<string>();
		void Listen(LogEntry entry) { lock (messages) messages.Add(entry.Message); }
		Logger.Instance.LogEntryAdded += Listen;
		FileEntry entry;
		try {
			entry = Sample(path, positions);
		}
		finally {
			Logger.Instance.LogEntryAdded -= Listen;
		}

		Assert.All(positions, p => Assert.NotNull(entry.grayBytes[entry.GetGrayBytesIndex(p, 0)]));
		FileEntry next = entry.ForNextFullSecond(0)!;
		Assert.NotNull(entry.grayBytes[next.GetGrayBytesIndex(positions[0], 0)]);
		Assert.Null(entry.grayBytes[next.GetGrayBytesIndex(positions[8], 0)]);
		Assert.False(entry.Flags.Has(EntryFlags.ThumbnailError) || entry.Flags.Has(EntryFlags.TooDark));
		Assert.False(FfmpegEngine.NeedsVideoSampling(entry, positions, 0, null));
		Assert.DoesNotContain(messages, m => m.Contains(path));
	}

	/// <summary>Only a video that is dark at all of its own positions is left out of the results.</summary>
	[SkippableTheory]
	[InlineData(Decoding.Process)]
	[InlineData(Decoding.Native)]
	[InlineData(Decoding.Worker)]
	public void DarkExtraSample_DoesNotMarkTheFileAsDark(Decoding decoding) {
		Use(decoding);
		var positions = ScanEngine.BuildSamplePositions(1);

		FileEntry entry = Sample(MakeClip("fades-out.mp4", "2.92", brightUntil: "1.25"), positions);

		Assert.True(GrayBytesUtils.VerifyGrayScaleValues(entry.grayBytes[1.0]!));
		Assert.False(GrayBytesUtils.VerifyGrayScaleValues(entry.grayBytes[1.5]!));
		Assert.False(entry.Flags.Has(EntryFlags.TooDark));
	}

	async Task<ScanEngine> Scan(string folder, bool native = false, Action<Settings>? configure = null) {
		var engine = new ScanEngine();
		engine.Settings.CustomDatabaseFolder = Directory.CreateDirectory(Path.Combine(_dir, "db")).FullName;
		engine.Settings.IncludeList.Add(folder);
		engine.Settings.UseNativeFfmpegBinding = native;
		engine.Settings.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		configure?.Invoke(engine.Settings);
		var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		engine.ScanDone += (_, _) => finished.TrySetResult(true);
		engine.ScanAborted += (_, _) => finished.TrySetResult(false);
		engine.StartSearch(searchAndCompare: true);
		Assert.True(await finished.Task.WaitAsync(TimeSpan.FromSeconds(60)), "The scan aborted.");
		return engine;
	}

	[SkippableTheory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ScanAndPairTest_FindTheCopies(bool native) {
		Use(native ? Decoding.Native : Decoding.Process);
		string videos = Directory.CreateDirectory(Path.Combine(_dir, "videos")).FullName;
		string shorter = MakeClip("shorter.mp4", "2.92", videos), longer = MakeClip("longer.mp4", "3.04", videos);

		var engine = await Scan(videos, native);

		Assert.Equal([longer, shorter], engine.Duplicates.Select(d => d.Path).Order());
		Assert.All(engine.Duplicates, d => Assert.InRange(d.Similarity, 98f, 100f));

		string report = await engine.TestFilePairAsync(shorter, longer);
		Assert.Contains("A: sampled at 1.0s; ends just before 3.0s, so also at 1.5s", report);
		Assert.Contains("The files end on both sides of a full second. With both sampled for 3.0s: ", report);
		Assert.Contains("DETECTED — these two files would be reported as duplicates", report);
		Assert.DoesNotContain("NOT DETECTED", report);
	}

	/// <summary>
	/// Entries of an older version lack the exact length and the extra samples. The next scan adds
	/// both once and keeps the samples it has. Files outside the scanned folders are not read for it.
	/// </summary>
	[SkippableTheory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ScanWithAnOlderDatabase_AddsWhatIsMissing(bool includeNonExisting) {
		Use(Decoding.Process);
		string videos = Directory.CreateDirectory(Path.Combine(_dir, "videos")).FullName;
		string elsewhere = Directory.CreateDirectory(Path.Combine(_dir, "elsewhere")).FullName;
		string shorter = MakeClip("shorter.mp4", "2.92", videos), longer = MakeClip("longer.mp4", "3.04", videos);
		string gone = MakeClip("gone.mp4", "2.92", videos), outside = MakeClip("outside.mp4", "2.92", elsewhere);
		await Scan(videos, configure: s => s.IncludeList.Add(elsewhere));

		foreach (FileEntry entry in DatabaseUtils.Database) {
			entry.mediaInfo!.ExactDuration = null;
			foreach (double key in entry.grayBytes.Keys.Where(k => k != entry.GetGrayBytesIndex(0.5f)).ToList()) {
				entry.grayBytes.Remove(key);
				entry.PHashes.Remove(key);
			}
			Assert.Single(entry.grayBytes).Value![0] = 1; // recognizable: black there, unlike any real sample
		}
		DatabaseUtils.SaveDatabase();
		File.Delete(gone);

		void OlderDatabase(Settings s) {
			s.ScanAgainstEntireDatabase = true;
			s.IncludeNonExistingFiles = includeNonExisting;
		}
		var engine = await Scan(videos, configure: OlderDatabase);

		var entries = DatabaseUtils.Database.ToDictionary(e => e.Path);
		Assert.All(entries.Values, e => Assert.Equal(1, e.grayBytes[e.GetGrayBytesIndex(0.5f)]![0]));
		Assert.Equal(TimeSpan.FromSeconds(2.92), entries[shorter].mediaInfo!.ExactDuration);
		Assert.Equal([1.0, 1.5], entries[shorter].grayBytes.Keys.Order());
		Assert.Equal(TimeSpan.FromSeconds(3.04), entries[longer].mediaInfo!.ExactDuration);
		foreach (string untouched in includeNonExisting ? new[] { gone, outside } : [outside]) {
			Assert.Null(entries[untouched].mediaInfo!.ExactDuration);
			Assert.Equal([1.0], entries[untouched].grayBytes.Keys);
		}
		Assert.Contains(engine.Duplicates, d => d.Path == shorter);
		Assert.Contains(engine.Duplicates, d => d.Path == longer);
		Assert.Contains(engine.Duplicates, d => d.Path == outside);
		Assert.Equal(includeNonExisting, engine.Duplicates.Any(d => d.Path == gone));

		byte[] extra = entries[shorter].grayBytes[1.5]!;
		extra[0] = 2;
		DatabaseUtils.SaveDatabase();
		await Scan(videos, configure: OlderDatabase);
		Assert.Equal(2, DatabaseUtils.Database.Single(e => e.Path == shorter).grayBytes[1.5]![0]); // not sampled again
	}
}
