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
using System.Drawing;
using FFmpeg.AutoGen;
using VDF.Core.FFTools;
using VDF.Core.FFTools.FFmpegNative;
using VDF.Core.Utils;
using VDF.IntegrationTests.Fixtures;

namespace VDF.IntegrationTests.FFTools;

/// <summary>
/// The native binding decodes with several threads and is on by default. Both must only make scans faster:
/// the frames are the same with any number of threads, and the same that the FFmpeg program takes.
/// </summary>
[Collection("Ffmpeg")]
public sealed class NativeDecodingTests(FfmpegFixture fixture) : IDisposable {
	readonly FfmpegStaticStateGuard _guard = new();

	public void Dispose() {
		VideoStreamDecoder.FilesInAllWorkers = 0;
		_guard.Dispose();
	}

	/// <summary>Makes a clip with the FFmpeg program; the last argument is its file name.</summary>
	string Make(params string[] arguments) {
		Skip.If(!fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(!fixture.FfmpegCliAvailable, fixture.FfmpegNotFoundReason);
		string path = Path.Combine(fixture.TempDir, arguments[^1]);
		var psi = new ProcessStartInfo(FfmpegEngine.FFmpegPath) { RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
		foreach (string argument in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-y" }.Concat(arguments[..^1]).Append(path))
			psi.ArgumentList.Add(argument);
		using var process = Process.Start(psi)!;
		string error = process.StandardError.ReadToEnd();
		process.WaitForExit();
		Assert.True(process.ExitCode == 0, error);
		return path;
	}

	[SkippableFact]
	public void Decoders_ShareTheProcessor() {
		Skip.If(!fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(fixture.H264_SingleKeyframe == null || fixture.SamplePng == null, "Test files not generated");
		int ThreadsNow() {
			using var decoder = new VideoStreamDecoder(fixture.H264_SingleKeyframe!);
			return decoder.ThreadCount;
		}
		int alone = VideoStreamDecoder.ThreadsFor(1, 1920, 1080, Environment.ProcessorCount);
		int oneOfTwo = VideoStreamDecoder.ThreadsFor(2, 1920, 1080, Environment.ProcessorCount);

		Assert.Equal(alone, ThreadsNow());
		using (new VideoStreamDecoder(fixture.H264_8bit!))
			Assert.Equal(oneOfTwo, ThreadsNow());
		Assert.Equal(alone, ThreadsNow());
		Assert.ThrowsAny<Exception>(() => new VideoStreamDecoder(Path.Combine(fixture.TempDir, "not-there.mp4")));
		Assert.Equal(alone, ThreadsNow());
		// In a decode worker the other files are in processes of their own.
		VideoStreamDecoder.FilesInAllWorkers = 2;
		Assert.Equal(oneOfTwo, ThreadsNow());

		VideoStreamDecoder.FilesInAllWorkers = 0;
		using var image = new VideoStreamDecoder(fixture.SamplePng!);
		Assert.Equal(1, image.ThreadCount);
	}

	/// <summary>
	/// With several threads, FFmpeg reports a broken picture later, here when the file has ended already. That
	/// must not cost the good pictures around it, which one thread can read: the last two of these 50 are.
	/// </summary>
	[SkippableFact]
	public void DamagedFile_GivesTheSameFrames_WithOneThreadAndWithSeveral() {
		Skip.If(fixture.H264_8bit == null, "H264 test video not generated");
		string damaged = Make("-i", fixture.H264_8bit!, "-c", "copy", "-bsf:v", "noise=amount='between(n,40,47)'", "damaged-end.mp4");
		(int Threads, long[] Frames) Read(int filesAtOnce) {
			VideoStreamDecoder.FilesInAllWorkers = filesAtOnce;
			using var decoder = new VideoStreamDecoder(damaged);
			return (decoder.ThreadCount, Enumerable.Range(0, 50).Select(i => {
				try { return decoder.TryDecodeFrame(out var frame, TimeSpan.FromSeconds(i / 25.0)) ? frame.pts : -1; }
				catch (FFInvalidExitCodeException) { return -2; }
			}).ToArray());
		}

		var one = Read(filesAtOnce: 1000);
		var several = Read(filesAtOnce: 1);

		Assert.Equal(1, one.Threads);
		Assert.Equal(VideoStreamDecoder.ThreadsFor(1, 320, 240, Environment.ProcessorCount), several.Threads);
		Assert.DoesNotContain(-1, one.Frames);
		Assert.Equal(one.Frames, several.Frames);
	}

	/// <summary>
	/// MPEG-TS and AVI are searched by decoding time, and with B-frames a keyframe is decoded before it is shown.
	/// For a moment right after one, the native binding used to return the next keyframe, two seconds later here.
	/// </summary>
	[SkippableTheory]
	[InlineData("libx264", "after-keyframe.ts")]
	[InlineData("mpeg4", "after-keyframe.avi")]
	public void MomentRightAfterAKeyframe_IsFound(string encoder, string name) {
		string clip = Make("-f", "lavfi", "-i", "color=c=gray:s=160x90:r=25:d=6,geq=lum='16+35*T':cb=128:cr=128",
			"-c:v", encoder, "-b:v", "1M", "-bf", "2", "-g", "50", "-pix_fmt", "yuv420p", name);
		double[] moments = [2.0, 2.04, 4.04];

		FfmpegEngine.UseNativeBinding = false;
		var program = FfmpegEngine.GetGrayFrames(clip, moments, extendedLogging: false);
		using var decoder = new VideoStreamDecoder(clip);
		foreach (var (moment, expected) in moments.Zip(program)) {
			Assert.True(decoder.TryDecodeFrame(out var frame, TimeSpan.FromSeconds(moment)));
			byte[] gray = Convert(frame, new Size(32, 32), AVPixelFormat.AV_PIX_FMT_GRAY8, 1);
			// The picture gets brighter all the time: by 1.6 levels from one frame to the next.
			Assert.InRange(gray[528], expected![528] - 1, expected[528] + 1);
			Assert.InRange(gray[528], 35 * moment * 255 / 219 - 3, 35 * moment * 255 / 219 + 3);
		}
	}

	static byte[] Convert(AVFrame frame, Size size, AVPixelFormat format, int bytesPerPixel) {
		using var converter = new VideoFrameConverter(new Size(frame.width, frame.height), (AVPixelFormat)frame.format, size, format, VideoFrameConverter.ScaleQuality.Bicubic, bitExact: false);
		AVFrame converted = converter.Convert(frame);
		byte[] pixels = new byte[size.Width * size.Height * bytesPerPixel];
		unsafe {
			for (int y = 0; y < size.Height; y++)
				new ReadOnlySpan<byte>(converted.data[0] + y * converted.linesize[0], size.Width * bytesPerPixel).CopyTo(pixels.AsSpan(y * size.Width * bytesPerPixel));
		}
		return pixels;
	}

	string MakeInColors(string encoder, string pixelFormat, string matrix, string range, string source, string name) {
		Skip.If(encoder == "libx265" && !fixture.HasLibx265 || encoder == "libvpx-vp9" && !fixture.HasLibvpxVp9, $"{encoder} not available");
		return Make("-f", "lavfi", "-i", source, "-vf", $"scale=out_color_matrix={matrix}:out_range={range},format={pixelFormat}", "-c:v", encoder,
			"-colorspace", matrix, "-color_range", range, $"{name}-{encoder}-{pixelFormat}-{matrix}-{range}.mkv");
	}

	/// <summary>
	/// A file that only the program can read is compared with others that were read natively, and with frames
	/// that an earlier version stored. Before, they were up to 3 % apart for these videos.
	/// </summary>
	[SkippableTheory]
	[InlineData("libx264", "yuv420p", "smpte170m", "tv")]
	[InlineData("libx264", "yuv420p", "bt709", "tv")]       // HD
	[InlineData("libx264", "yuv420p", "bt709", "pc")]       // phones
	[InlineData("libx265", "yuv420p10le", "bt2020nc", "tv")] // HDR
	[InlineData("libx265", "yuv420p10le", "bt709", "pc")]
	[InlineData("libvpx-vp9", "yuv420p", "bt709", "pc")]
	public void ComparisonFrames_AreTheSame_AsTheProgramTakes(string encoder, string pixelFormat, string matrix, string range) {
		string clip = MakeInColors(encoder, pixelFormat, matrix, range, "testsrc2=s=320x180:r=25:d=2", "same");
		byte[] Read(bool native) {
			(FfmpegEngine.UseNativeBinding, FfmpegEngine.HardwareAccelerationMode) = (native, FFHardwareAccelerationMode.none);
			return FfmpegEngine.GetThumbnail(new FfmpegSettings { File = clip, Position = TimeSpan.FromSeconds(1), GrayScale = 1 }, extendedLogging: false)!;
		}

		float difference = GrayBytesUtils.PercentageDifference(Read(native: true), Read(native: false));

		Assert.True(difference < 0.001f, $"{difference:P2} apart");
	}

	/// <summary>HD videos store colours by another formula than older ones, and some use the full range of values.</summary>
	[SkippableTheory]
	[InlineData("libx264", "yuv420p", "smpte170m", "tv")]
	[InlineData("libx264", "yuv420p", "bt709", "tv")]
	[InlineData("libx264", "yuv420p", "bt709", "pc")]
	[InlineData("libx265", "yuv420p10le", "bt2020nc", "tv")]
	[InlineData("libvpx-vp9", "yuv420p", "bt709", "pc")]
	public void Colors_AreThoseOfTheVideo(string encoder, string pixelFormat, string matrix, string range) {
		string clip = MakeInColors(encoder, pixelFormat, matrix, range, "color=c=0x28C83C:s=128x96:r=25:d=1", "green");

		using var decoder = new VideoStreamDecoder(clip);
		Assert.True(decoder.TryDecodeFrame(out var frame, TimeSpan.FromSeconds(0.5)));
		byte[] pixels = Convert(frame, new Size(64, 48), AVPixelFormat.AV_PIX_FMT_RGB24, 3);

		// With the formula of older videos, the green would be 19 to 26 levels too bright.
		int middle = (24 * 64 + 32) * 3;
		Assert.InRange(pixels[middle], 0x28 - 8, 0x28 + 8);
		Assert.InRange(pixels[middle + 1], 0xC8 - 8, 0xC8 + 8);
		Assert.InRange(pixels[middle + 2], 0x3C - 8, 0x3C + 8);
	}
}
