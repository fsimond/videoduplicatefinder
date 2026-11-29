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

using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using VDF.Core.FFTools.FFmpegNative;
using VDF.IntegrationTests.Fixtures;

namespace VDF.IntegrationTests.FFTools;

/// <summary>
/// Native hardware decoding must share one device context per device type instead of
/// creating a device (CUDA context, D3D11 device...) for every file. Skips on machines
/// without a usable hardware decoder.
/// </summary>
[Collection("Ffmpeg")]
public class HardwareDeviceCacheTests {
	readonly FfmpegFixture _fixture;

	public HardwareDeviceCacheTests(FfmpegFixture fixture) => _fixture = fixture;

	static AVHWDeviceType[] Candidates =>
		RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? [AVHWDeviceType.AV_HWDEVICE_TYPE_D3D11VA, AVHWDeviceType.AV_HWDEVICE_TYPE_CUDA, AVHWDeviceType.AV_HWDEVICE_TYPE_DXVA2] :
		RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? [AVHWDeviceType.AV_HWDEVICE_TYPE_VIDEOTOOLBOX] :
		[AVHWDeviceType.AV_HWDEVICE_TYPE_VAAPI, AVHWDeviceType.AV_HWDEVICE_TYPE_CUDA];

	static unsafe AVHWDeviceType? FirstUsableDevice() {
		foreach (var type in Candidates) {
			try {
				AVBufferRef* reference = HardwareDeviceCache.GetReference(type);
				ffmpeg.av_buffer_unref(&reference);
				return type;
			}
			catch { /* no such device on this machine */ }
		}
		return null;
	}

	[SkippableFact]
	public void DecodingSeveralFiles_CreatesTheDeviceOnce() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(_fixture.H264_8bit == null || _fixture.H264_Different == null, "H264 test videos not generated");
		AVHWDeviceType? device = FirstUsableDevice();
		Skip.If(device == null, "No hardware decoding device available");

		int createdBefore = HardwareDeviceCache.CreatedCount;
		string[] files = [_fixture.H264_8bit!, _fixture.H264_Different!, _fixture.H264_8bit!, _fixture.H264_Different!];
		foreach (string file in files) {
			using var vsd = new VideoStreamDecoder(file, device.Value);
			Assert.True(vsd.TryDecodeFrame(out var frame, TimeSpan.FromSeconds(1)), $"hardware decode failed for {file}");
			Assert.True(frame.width > 0 && frame.height > 0);
		}
		// The probe above already created (and cached) the device.
		Assert.Equal(createdBefore, HardwareDeviceCache.CreatedCount);
	}

	[SkippableFact]
	public void DecodersOnSeveralThreads_ShareTheDevice() {
		Skip.If(!_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		Skip.If(_fixture.H264_8bit == null, "H264 test video not generated");
		AVHWDeviceType? device = FirstUsableDevice();
		Skip.If(device == null, "No hardware decoding device available");

		int createdBefore = HardwareDeviceCache.CreatedCount;
		Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i => {
			using var vsd = new VideoStreamDecoder(_fixture.H264_8bit!, device.Value);
			Assert.True(vsd.TryDecodeFrame(out _, TimeSpan.FromSeconds(0.5 + i * 0.1)));
		});
		Assert.Equal(createdBefore, HardwareDeviceCache.CreatedCount);
	}
}
