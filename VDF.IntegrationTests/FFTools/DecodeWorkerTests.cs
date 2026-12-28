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

using System.Diagnostics;
using System.Runtime.InteropServices;
using VDF.Core;
using VDF.Core.FFTools;
using VDF.Core.FFTools.DecodeWorker;
using VDF.IntegrationTests.Fixtures;

namespace VDF.IntegrationTests.FFTools;

/// <summary>
/// Native decoding isolated in decode worker processes must produce exactly what the
/// in-process native binding produces, survive a worker that dies mid-request, and hand the
/// dead worker's file back as a crash. The worker executable is the vdf-cli built next to
/// this test project (its Main runs <see cref="DecodeWorkerHost.TryRun"/> first).
/// </summary>
[Collection("Ffmpeg")]
public sealed class DecodeWorkerTests : IDisposable {
	readonly FfmpegFixture _fixture;
	readonly DecodeWorkerPool? _pool;
	readonly FfmpegStaticStateGuard _guard = new();

	public DecodeWorkerTests(FfmpegFixture fixture) {
		_fixture = fixture;
		string? cli = FindCli();
		if (cli != null) {
			DecodeWorkerPool.ConfigureLauncher(cli);
			_pool = new DecodeWorkerPool();
		}
	}

	public void Dispose() {
		_pool?.Dispose();
		_guard.Dispose();
	}

	/// <summary>VDF.CLI/bin/&lt;configuration&gt;/net11.0/vdf-cli next to this test's own bin folder.</summary>
	internal static string? FindCli() {
		var testBin = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
		// <repo>/VDF.IntegrationTests/bin/<configuration>/<tfm>
		DirectoryInfo? tfm = testBin, configuration = tfm.Parent, bin = configuration?.Parent, project = bin?.Parent, repo = project?.Parent;
		if (repo == null || configuration == null)
			return null;
		string exe = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "vdf-cli.exe" : "vdf-cli";
		string path = Path.Combine(repo.FullName, "VDF.CLI", "bin", configuration.Name, tfm.Name, exe);
		return File.Exists(path) ? path : null;
	}

	void SkipUnlessReady() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(_pool == null, "vdf-cli build not found next to the test project");
		Skip.If(_fixture.H264_8bit == null, "H264 test video not generated");
	}

	static void UseInProcessNative() {
		FfmpegEngine.DecodeWorkers = null;
		FfmpegEngine.UseNativeBinding = true;
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
	}

	void UseWorkers() {
		FfmpegEngine.UseNativeBinding = false;
		FfmpegEngine.DecodeWorkers = _pool;
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
	}

	[SkippableFact]
	public void ProbeAndSample_MatchesInProcessNative() {
		SkipUnlessReady();
		var positions = ScanEngine.BuildSamplePositions(4);

		UseInProcessNative();
		var reference = new FileEntry(_fixture.H264_8bit!);
		using (var decoder = FfmpegEngine.OpenNativeForProbe(reference.Path, false, out MediaInfo? info)) {
			reference.mediaInfo = info;
		}
		Assert.True(FfmpegEngine.GetGrayBytesFromVideo(reference, positions, 0, false));

		UseWorkers();
		var entry = new FileEntry(_fixture.H264_8bit!);
		var prefetched = FfmpegEngine.ProbeAndSampleInWorker(entry, positions, 0, null, false, out bool crashed);
		Assert.False(crashed);
		Assert.NotNull(prefetched?.MediaInfo);
		entry.mediaInfo = prefetched!.MediaInfo;
		Assert.Equal(reference.mediaInfo!.Duration, entry.mediaInfo!.Duration);
		Assert.Equal(reference.mediaInfo.Streams.Length, entry.mediaInfo.Streams.Length);
		Assert.True(FfmpegEngine.GetGrayBytesFromVideo(entry, positions, 0, false, prefetched: prefetched));

		Assert.Equal(reference.grayBytes.Keys.Order(), entry.grayBytes.Keys.Order());
		foreach (var (key, gray) in reference.grayBytes) {
			Assert.Equal(gray, entry.grayBytes[key]);
			Assert.Equal(reference.PHashes[key], entry.PHashes[key]);
		}
	}

	[SkippableFact]
	public void Sampling_WithCachedMediaInfo_FillsOnlyMissingPositions() {
		SkipUnlessReady();
		UseWorkers();
		var positions = ScanEngine.BuildSamplePositions(3);
		var entry = new FileEntry(_fixture.H264_8bit!) { mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(2), Streams = [] } };
		double cachedKey = entry.GetGrayBytesIndex(positions[1], 0);
		byte[] cached = new byte[1024];
		entry.grayBytes[cachedKey] = cached;
		Assert.True(FfmpegEngine.GetGrayBytesFromVideo(entry, positions, 0, false));
		Assert.Equal(3, entry.grayBytes.Count);
		Assert.Same(cached, entry.grayBytes[cachedKey]);
	}

	string MakeWithSound(string name) {
		string file = Path.Combine(_fixture.TempDir, name);
		var psi = new ProcessStartInfo(FfmpegEngine.FFmpegPath,
			$"-y -v error -f lavfi -i testsrc=size=160x120:rate=10:duration=20 -f lavfi -i \"sine=frequency=330:duration=20,volume=0.5\" " +
			$"-f lavfi -i \"sine=frequency=523:duration=20\" -filter_complex \"[1:a][2:a]amix=inputs=2[a]\" -map 0:v -map \"[a]\" " +
			$"-c:v libx264 -preset ultrafast -c:a aac -shortest \"{file}\"") { CreateNoWindow = true, UseShellExecute = false };
		using var p = Process.Start(psi)!;
		p.WaitForExit(60_000);
		Skip.If(!File.Exists(file), "audio test clip not generated");
		return file;
	}

	[SkippableFact]
	public void AudioFingerprint_MatchesInProcessNative() {
		SkipUnlessReady();
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		string file = MakeWithSound("worker-audio.mp4");

		UseInProcessNative();
		uint[]? reference = ChromaprintEngine.ExtractFingerprint(file, false);
		UseWorkers();
		var progress = new List<double>();
		uint[]? isolated = ChromaprintEngine.ExtractFingerprint(file, false, default, progress.Add);
		Assert.NotNull(reference);
		Assert.True(reference!.Length >= 15, $"expected ~20 fingerprint words, got {reference.Length}");
		Assert.Equal(reference, isolated);
		Assert.NotEmpty(progress); // forwarded from the worker

		// The near-miss check reads a clip again with its start moved. That read belongs in a
		// worker too; the FFmpeg process, its fallback, reports no progress.
		progress.Clear();
		uint[][]? isolatedShifted = ChromaprintEngine.ExtractShiftedFingerprints(file, false, default, progress.Add);
		// Without a listener, as the near-miss check and the file pair test call it, the worker
		// reports progress all the same; that must not break the conversation.
		Assert.Equal(isolatedShifted, ChromaprintEngine.ExtractShiftedFingerprints(file, false));
		Assert.Equal(reference, ChromaprintEngine.ExtractFingerprint(file, false));
		UseInProcessNative();
		uint[][]? shifted = ChromaprintEngine.ExtractShiftedFingerprints(file, false);
		Assert.NotNull(shifted);
		Assert.Equal(ChromaprintEngine.SubSecondSteps - 1, shifted!.Length);
		Assert.Equal(shifted, isolatedShifted);
		Assert.NotEmpty(progress);
	}

	[SkippableFact]
	public void Thumbnail_MatchesInProcessNative() {
		SkipUnlessReady();
		var settings = new FfmpegSettings { File = _fixture.H264_8bit!, Position = TimeSpan.FromSeconds(1), GrayScale = 1 };
		UseInProcessNative();
		byte[]? reference = FfmpegEngine.GetThumbnail(settings, false);
		UseWorkers();
		byte[]? isolated = FfmpegEngine.GetThumbnail(settings, false);
		Assert.NotNull(reference);
		Assert.Equal(reference, isolated);
	}

	[SkippableFact]
	public void ImageGray_MatchesInProcessNative() {
		SkipUnlessReady();
		Skip.If(_fixture.SampleJpeg == null, "JPEG test image not generated");
		UseInProcessNative();
		Assert.True(FfmpegEngine.TryGetImageInfoAndGrayBytes(_fixture.SampleJpeg!, out byte[]? reference, out int w, out int h, false));
		UseWorkers();
		Assert.True(FfmpegEngine.TryGetImageInfoAndGrayBytes(_fixture.SampleJpeg!, out byte[]? isolated, out int w2, out int h2, false));
		Assert.Equal(reference, isolated);
		Assert.Equal((w, h), (w2, h2));
	}

	[SkippableFact]
	public void CrashedWorker_IsReportedAndReplaced() {
		SkipUnlessReady();
		UseWorkers();
		int startedBefore = _pool!.StartedCount;
		Assert.Equal(WorkerOutcome.Crashed, _pool.CrashOneWorkerForTest());

		// The next request gets a fresh worker and succeeds.
		byte[]? gray = FfmpegEngine.GetThumbnail(new FfmpegSettings { File = _fixture.H264_8bit!, Position = TimeSpan.FromSeconds(1), GrayScale = 1 }, false);
		Assert.NotNull(gray);
		Assert.Equal(startedBefore + 2, _pool.StartedCount);
	}

	[SkippableFact]
	public void Workers_AreReusedAcrossFiles() {
		SkipUnlessReady();
		UseWorkers();
		var settings = new FfmpegSettings { File = _fixture.H264_8bit!, Position = TimeSpan.FromSeconds(1), GrayScale = 1 };
		Assert.NotNull(FfmpegEngine.GetThumbnail(settings, false));
		int started = _pool!.StartedCount;
		for (int i = 0; i < 5; i++)
			Assert.NotNull(FfmpegEngine.GetThumbnail(settings, false));
		Assert.Equal(started, _pool.StartedCount);
	}

	/// <summary>The workers read several files at the same time and share the processor, so each is told how many there are.</summary>
	[SkippableFact]
	public void Requests_SayHowManyFilesAreReadAtTheSameTime() {
		SkipUnlessReady();
		UseWorkers();
		string file = MakeWithSound("worker-requests.mp4");
		var filesAtOnce = new List<int>();

		Assert.NotNull(_pool!.ExtractAudioFingerprints(file, [0], false, default, _ => {
			filesAtOnce.Add(_pool.CurrentConfig(false).FilesAtOnce);
			if (filesAtOnce.Count == 1)
				Assert.NotNull(_pool.ExtractAudioFingerprints(file, [0], false, default, _ => filesAtOnce.Add(_pool.CurrentConfig(false).FilesAtOnce), out WorkerOutcome _));
		}, out WorkerOutcome _));

		Assert.Equal(1, filesAtOnce[0]);
		Assert.Contains(2, filesAtOnce);
		Assert.Equal(1, filesAtOnce[^1]);
		Assert.Equal(0, _pool.CurrentConfig(false).FilesAtOnce);
	}

	/// <summary>The threads of a decoder can use the whole processor, but whoever works on the PC comes first.</summary>
	[SkippableFact]
	public void Worker_RunsAtALowerPriority() {
		SkipUnlessReady();
		using var worker = DecodeWorkerClient.Start(new ProcessStartInfo(FindCli()!, DecodeWorkerProtocol.WorkerArgument), TimeSpan.FromSeconds(30), out string? error);
		Assert.True(worker != null, error);
		using var process = Process.GetProcessById(worker.ProcessId);
		Assert.Equal(ProcessPriorityClass.BelowNormal, process.PriorityClass);
	}

	[SkippableFact]
	public void UnstartableWorker_FallsBackToTheProcess() {
		SkipUnlessReady();
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		DecodeWorkerPool.ConfigureLauncher(Path.Combine(Path.GetTempPath(), "no-such-vdf-worker-" + Guid.NewGuid().ToString("N")));
		try {
			using var pool = new DecodeWorkerPool();
			FfmpegEngine.UseNativeBinding = false;
			FfmpegEngine.DecodeWorkers = pool;
			byte[]? gray = FfmpegEngine.GetThumbnail(new FfmpegSettings { File = _fixture.H264_8bit!, Position = TimeSpan.FromSeconds(1), GrayScale = 1 }, false);
			Assert.NotNull(gray); // produced by the FFmpeg process fallback
			Assert.Equal(0, pool.StartedCount);
		}
		finally {
			DecodeWorkerPool.ConfigureLauncher(FindCli()!);
		}
	}
}
