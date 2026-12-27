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
using VDF.IntegrationTests.Fixtures;

namespace VDF.IntegrationTests.FFTools;

/// <summary>
/// With the native binding the scan reads the media info from the decoder it opens for frame
/// sampling instead of running ffprobe. Everything stored in the database (duration → sample
/// positions, the metadata columns, HDR, cover-art and language detection) must come out the
/// same as from ffprobe's JSON.
/// </summary>
[Collection("Ffmpeg")]
public sealed class NativeMediaInfoParityTests : IDisposable {
	readonly FfmpegFixture _fixture;
	readonly string dir = Path.Combine(Path.GetTempPath(), $"vdf_mediainfo_{Guid.NewGuid():N}");

	public NativeMediaInfoParityTests(FfmpegFixture fixture) {
		_fixture = fixture;
		Directory.CreateDirectory(dir);
	}

	public void Dispose() {
		try { Directory.Delete(dir, true); } catch { }
	}

	string? Make(string name, params string[] args) {
		string output = Path.Combine(dir, name);
		var psi = new ProcessStartInfo(FfmpegEngine.FFmpegPath) { RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
		foreach (string a in new[] { "-hide_banner", "-loglevel", "error", "-y" }.Concat(args).Append(output))
			psi.ArgumentList.Add(a);
		using var p = Process.Start(psi)!;
		p.StandardError.ReadToEnd();
		p.WaitForExit();
		return p.ExitCode == 0 && File.Exists(output) ? output : null;
	}

	IEnumerable<string> Files() {
		foreach (string? f in new[] { _fixture.H264_8bit, _fixture.H264_Anamorphic, _fixture.HEVC_10bit, _fixture.VP9, _fixture.Mp4WithCreationTime })
			if (f != null) yield return f;

		string srt = Path.Combine(dir, "subs.srt");
		File.WriteAllText(srt, "1\n00:00:00,000 --> 00:00:01,000\nHallo\n\n");
		// Matroska, two tagged audio tracks (5.1 + stereo), tagged and untagged subtitles.
		string? mkv = Make("tracks.mkv",
			"-f", "lavfi", "-i", "testsrc2=size=320x240:rate=24000/1001:duration=3",
			"-f", "lavfi", "-i", "sine=frequency=440:duration=3",
			"-f", "lavfi", "-i", "sine=frequency=880:duration=3", "-i", srt, "-i", srt,
			"-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3:s", "-map", "4:s",
			"-c:v", "libx264", "-preset", "veryfast", "-c:a", "ac3", "-ac:a:0", "6", "-ac:a:1", "2", "-c:s", "srt",
			"-metadata:s:a:0", "language=ger", "-metadata:s:a:1", "language=eng", "-metadata:s:s:0", "language=fre");
		if (mkv != null) yield return mkv;
		// mp4 with cover art (attached picture) next to the real video, untagged ("und") audio.
		string? cover = Make("cover.jpg", "-f", "lavfi", "-i", "color=red:size=200x200", "-frames:v", "1");
		if (cover != null) {
			string? withCover = Make("cover.mp4",
				"-f", "lavfi", "-i", "testsrc=size=320x180:rate=30:duration=2",
				"-f", "lavfi", "-i", "sine=duration=2", "-i", cover,
				"-map", "0:v", "-map", "1:a", "-map", "2:v",
				"-c:v:0", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-c:v:1", "mjpeg", "-disposition:v:1", "attached_pic");
			if (withCover != null) yield return withCover;
		}
		// HDR10 (PQ transfer) HEVC.
		if (_fixture.HasLibx265) {
			string? hdr = Make("hdr10.mp4",
				"-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25:duration=2",
				"-c:v", "libx265", "-preset", "ultrafast", "-pix_fmt", "yuv420p10le",
				"-x265-params", "log-level=error:colorprim=bt2020:transfer=smpte2084:colormatrix=bt2020nc");
			if (hdr != null) yield return hdr;
		}
	}

	[SkippableFact]
	public void NativeMediaInfo_MatchesFfprobe() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		using var guard = new FfmpegStaticStateGuard();
		FfmpegEngine.UseNativeBinding = true;
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.none;

		int compared = 0;
		bool sawHdr = false, sawCover = false, sawLanguage = false;
		foreach (string file in Files()) {
			MediaInfo probe = FFProbeEngine.GetMediaInfo(file, extendedLogging: false)
				?? throw new Xunit.Sdk.XunitException($"ffprobe failed on {file}");
			using var decoder = FfmpegEngine.OpenNativeForProbe(file, extendedLogging: false, out MediaInfo? native);
			Assert.NotNull(decoder);
			Assert.NotNull(native);
			string name = Path.GetFileName(file);

			Assert.Equal(probe.Duration, native!.Duration);
			Assert.NotNull(probe.ExactDuration);
			Assert.Equal(probe.ExactDuration, native.ExactDuration);
			Assert.Equal(probe.Streams.Length, native.Streams.Length);
			for (int i = 0; i < probe.Streams.Length; i++) {
				var p = probe.Streams[i];
				var n = native.Streams[i];
				string at = $"{name} stream {i}";
				Assert.True(p.Index == n.Index, $"{at}: index {p.Index} vs {n.Index}");
				Assert.True(p.CodecName == n.CodecName, $"{at}: codec {p.CodecName} vs {n.CodecName}");
				Assert.True(p.CodecLongName == n.CodecLongName, $"{at}: codec long name {p.CodecLongName} vs {n.CodecLongName}");
				Assert.True(p.CodecType == n.CodecType, $"{at}: type {p.CodecType} vs {n.CodecType}");
				Assert.True(p.Width == n.Width && p.Height == n.Height, $"{at}: size {p.Width}x{p.Height} vs {n.Width}x{n.Height}");
				Assert.True(p.PixelFormat == n.PixelFormat, $"{at}: pix_fmt {p.PixelFormat} vs {n.PixelFormat}");
				Assert.True(p.FrameRate == n.FrameRate, $"{at}: frame rate {p.FrameRate} vs {n.FrameRate}");
				Assert.True(p.SampleRate == n.SampleRate, $"{at}: sample rate {p.SampleRate} vs {n.SampleRate}");
				Assert.True(p.Channels == n.Channels, $"{at}: channels {p.Channels} vs {n.Channels}");
				Assert.True(p.ChannelLayout == n.ChannelLayout, $"{at}: layout {p.ChannelLayout} vs {n.ChannelLayout}");
				Assert.True(p.BitRate == n.BitRate, $"{at}: bit rate {p.BitRate} vs {n.BitRate}");
				Assert.True(p.HdrFormat == n.HdrFormat, $"{at}: HDR {p.HdrFormat} vs {n.HdrFormat}");
				Assert.True(p.IsAttachedPicture == n.IsAttachedPicture, $"{at}: attached pic {p.IsAttachedPicture} vs {n.IsAttachedPicture}");
				Assert.True(p.Language == n.Language, $"{at}: language '{p.Language}' vs '{n.Language}'");
				sawHdr |= n.HdrFormat == "HDR10";
				sawCover |= n.IsAttachedPicture;
				sawLanguage |= n.Language == "ger";
			}
			compared++;
		}
		Assert.True(compared >= 3, $"only {compared} file(s) compared");
		Assert.True(sawCover, "cover-art file was not generated or not detected");
		Assert.True(sawLanguage, "language-tagged file was not generated or not detected");
		if (_fixture.HasLibx265)
			Assert.True(sawHdr, "HDR10 file was not detected");
	}

	[SkippableFact]
	public void ProbeDecoder_IsReusedBySampling() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(_fixture.H264_8bit == null, "H264 test video not generated");
		using var guard = new FfmpegStaticStateGuard();
		FfmpegEngine.UseNativeBinding = true;
		FfmpegEngine.HardwareAccelerationMode = FFHardwareAccelerationMode.none;

		var decoder = FfmpegEngine.OpenNativeForProbe(_fixture.H264_8bit!, extendedLogging: false, out MediaInfo? info);
		Assert.NotNull(decoder);
		var entry = new FileEntry(_fixture.H264_8bit!) { mediaInfo = info };
		var positions = ScanEngine.BuildSamplePositions(3);
		Assert.True(FfmpegEngine.GetGrayBytesFromVideo(entry, positions, 0, extendedLogging: false, openDecoder: decoder));
		Assert.Equal(3, entry.grayBytes.Count);

		// Same frames as a sampler that opens the file itself.
		var reference = new FileEntry(_fixture.H264_8bit!) { mediaInfo = info };
		Assert.True(FfmpegEngine.GetGrayBytesFromVideo(reference, positions, 0, extendedLogging: false));
		foreach (var (key, bytes) in reference.grayBytes)
			Assert.Equal(bytes, entry.grayBytes[key]);
	}

	[SkippableFact]
	public void NativeProbe_NotAVideo_ReturnsNullForFfprobeFallback() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		using var guard = new FfmpegStaticStateGuard();
		FfmpegEngine.UseNativeBinding = true;
		string junk = Path.Combine(dir, "junk.mp4");
		File.WriteAllBytes(junk, new byte[4096]);
		Assert.Null(FfmpegEngine.OpenNativeForProbe(junk, extendedLogging: false, out MediaInfo? info));
		Assert.Null(info);
	}
}
