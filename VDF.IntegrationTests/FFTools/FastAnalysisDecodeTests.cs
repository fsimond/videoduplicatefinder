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
using VDF.Core;
using VDF.Core.FFTools;
using VDF.Core.Utils;
using VDF.IntegrationTests.Fixtures;

namespace VDF.IntegrationTests.FFTools;

/// <summary>
/// The fast analysis decode (no deblocking, no non-reference frames while seeking) must stay
/// a faithful stand-in for the full decode on the frames VDF compares, on both the native and
/// the process path. The fixture clips are x264 "ultrafast" (no deblocking, no B-frames), so
/// these tests encode their own clip the way real-world files are: deblocked, B-frames, long GOP.
/// </summary>
[Collection("Ffmpeg")]
public sealed class FastAnalysisDecodeTests : IDisposable {
	readonly FfmpegFixture _fixture;
	readonly string? _clip;
	const int ClipSeconds = 20;

	public FastAnalysisDecodeTests(FfmpegFixture fixture) {
		_fixture = fixture;
		if (!fixture.FfmpegCliAvailable)
			return;
		string path = Path.Combine(fixture.TempDir, "fast-decode-bframes.mp4");
		if (!File.Exists(path)) {
			var psi = new ProcessStartInfo(FfmpegEngine.FFmpegPath,
				$"-y -v error -f lavfi -i testsrc2=duration={ClipSeconds}:size=640x360:rate=30 " +
				$"-c:v libx264 -preset veryfast -g 300 -bf 3 -pix_fmt yuv420p \"{path}\"") {
				CreateNoWindow = true, UseShellExecute = false,
			};
			using var p = Process.Start(psi)!;
			p.WaitForExit(60_000);
		}
		_clip = File.Exists(path) ? path : null;
	}

	public void Dispose() { }

	static Dictionary<double, byte[]?> Sample(string file, bool native, bool fast, List<float> positions) {
		FfmpegEngine.UseNativeBinding = native;
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		FfmpegEngine.FastAnalysisDecode = fast;
		var entry = new FileEntry(file) { mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(ClipSeconds) } };
		Assert.True(FfmpegEngine.GetGrayBytesFromVideo(entry, positions, 0, extendedLogging: false), $"sampling failed (native={native}, fast={fast})");
		return entry.grayBytes;
	}

	void AssertFastMatchesFull(bool native) {
		var positions = ScanEngine.BuildSamplePositions(4);
		var full = Sample(_clip!, native, fast: false, positions);
		var fast = Sample(_clip!, native, fast: true, positions);
		Assert.Equal(full.Keys.Order(), fast.Keys.Order());
		foreach (double key in full.Keys) {
			float drift = GrayBytesUtils.PercentageDifference(full[key]!, fast[key]!);
			// The default match threshold tolerates 4%; the fast decode may use at most half
			// of that. testsrc2 changes on every frame, so landing on the next reference frame
			// shows up more here (~1%) than on natural footage (measured <= 0.6% on long-GOP
			// 1080p H.264 and HEVC).
			Assert.True(drift < 0.02f, $"fast analysis decode drifted {drift:P2} at {key:0.00}s (native={native})");
		}
	}

	[SkippableFact]
	public void Native_FastDecode_StaysCloseToFullDecode() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(_clip == null, "B-frame test clip not generated");
		using var guard = new FfmpegStaticStateGuard();
		AssertFastMatchesFull(native: true);
	}

	[SkippableFact]
	public void Process_FastDecode_StaysCloseToFullDecode() {
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		Skip.If(_clip == null, "B-frame test clip not generated");
		using var guard = new FfmpegStaticStateGuard();
		AssertFastMatchesFull(native: false);
	}

	[SkippableTheory]
	[InlineData(true)]
	[InlineData(false)]
	public void FastDecode_PositionAtTheVeryEnd_StillDecodes(bool native) {
		Skip.If(native && !_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		Skip.If(_clip == null, "B-frame test clip not generated");
		using var guard = new FfmpegStaticStateGuard();
		// The last frames of a B-frame stream are non-reference frames: skipping them can run
		// out of frames before the target. The decoders retry with the full decode.
		var positions = new List<float> { (ClipSeconds - 0.04f) / ClipSeconds };
		var fast = Sample(_clip!, native, fast: true, positions);
		Assert.All(fast.Values, v => Assert.Equal(1024, v!.Length));
	}

	/// <summary>
	/// AVI stores no presentation timestamps, so its keyframe decodes without one. The fast
	/// decode, which also skips frames on the way, must get past that keyframe to the picture
	/// at the target (color bars from 2 s on) instead of returning the one seconds before it.
	/// </summary>
	[SkippableFact]
	public void Native_FastDecode_KeyframeWithoutPts_ReachesTheTarget() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		Skip.If(_fixture.Mpeg4Avi_NoKeyframePts == null, "AVI test video not generated");
		using var guard = new FfmpegStaticStateGuard();
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		var positions = new[] { 1.0, 3.0 };
		FfmpegEngine.UseNativeBinding = true;
		FfmpegEngine.FastAnalysisDecode = true;
		var fast = FfmpegEngine.GetGrayFrames(_fixture.Mpeg4Avi_NoKeyframePts!, positions, extendedLogging: false);
		FfmpegEngine.UseNativeBinding = false;
		FfmpegEngine.FastAnalysisDecode = false;
		var full = FfmpegEngine.GetGrayFrames(_fixture.Mpeg4Avi_NoKeyframePts!, positions, extendedLogging: false);
		for (int i = 0; i < positions.Length; i++) {
			float drift = GrayBytesUtils.PercentageDifference(full[i]!, fast[i]!);
			Assert.True(drift < 0.05f, $"fast native decode is {drift:P2} away from the process at {positions[i]}s");
		}
	}

	[SkippableTheory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ChangingDecodeMode_ResamplesCachedVideoBeforeMatchingItsCopy(bool native) {
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		Skip.If(native && !_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		string? cli = DecodeWorkerTests.FindCli();
		Skip.If(cli == null, "vdf-cli build not found next to the test project");

		string root = Path.Combine(_fixture.TempDir, Guid.NewGuid().ToString("N"));
		string media = Directory.CreateDirectory(Path.Combine(root, "media")).FullName;
		string db = Directory.CreateDirectory(Path.Combine(root, "db")).FullName;
		string original = Path.Combine(media, "original.mp4");

		// With a fixed GOP and no B-pyramid, the bright frames at the midpoint
		// are non-reference frames. Fast decoding returns the dark reference frame.
		var ffmpeg = new ProcessStartInfo(FfmpegEngine.FFmpegPath);
		foreach (string arg in new[] {
			"-v", "error", "-f", "lavfi", "-i", "color=c=0x303030:s=160x120:r=25:d=4",
			"-vf", "drawbox=x=0:y=0:w=iw:h=ih:c=0xe0e0e0:t=fill:enable='between(n,49,51)'",
			"-c:v", "libx264", "-threads", "2", "-x264-params",
			"keyint=100:min-keyint=100:scenecut=0:bframes=3:b-adapt=0:b-pyramid=none", original
		})
			ffmpeg.ArgumentList.Add(arg);
		await RunAsync(ffmpeg);

		await RunCliAsync("scan", "--fast-analysis-decode");
		string copy = Path.Combine(media, "copy.mp4");
		File.Copy(original, copy);
		string result = await RunCliAsync("scan-and-compare", "--full-decode", "--include-non-existing");

		Assert.Contains("Found 1 duplicate group(s), 2 total file(s).", result);
		Assert.Contains(original, result);
		Assert.Contains(copy, result);

		Task<string> RunCliAsync(string command, params string[] extra) {
			var start = new ProcessStartInfo(cli!);
			foreach (string arg in new[] { command, "--include", media, "--db", db })
				start.ArgumentList.Add(arg);
			if (native)
				start.ArgumentList.Add("--native-ffmpeg");
			foreach (string arg in extra)
				start.ArgumentList.Add(arg);
			return RunAsync(start);
		}
	}

	static async Task<string> RunAsync(ProcessStartInfo start) {
		start.UseShellExecute = false;
		start.CreateNoWindow = true;
		start.RedirectStandardOutput = true;
		start.RedirectStandardError = true;
		using var process = Process.Start(start)!;
		Task<string> output = process.StandardOutput.ReadToEndAsync();
		Task<string> errors = process.StandardError.ReadToEndAsync();
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
		try {
			await process.WaitForExitAsync(timeout.Token);
		}
		catch (OperationCanceledException) {
			if (!process.HasExited)
				process.Kill(entireProcessTree: true);
			throw;
		}
		Assert.True(process.ExitCode == 0, await errors);
		return await output;
	}
}
