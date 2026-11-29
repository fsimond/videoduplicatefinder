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

using FFmpeg.AutoGen;

namespace VDF.Core.FFTools.FFmpegNative {
	/// <summary>
	/// One hardware device context per device type for the whole process. Creating a device
	/// (a CUDA context, a D3D11 device, a VAAPI display...) costs far more than decoding the
	/// one to four frames a scan samples per file, and the native decoder used to create one
	/// for every file. Decoders now get a new reference to the shared device instead; the
	/// FFmpeg CLI does the same for all decoders of one process. The shared context lives for
	/// the rest of the process. A failed creation is not cached, so the next file retries.
	/// </summary>
	internal static unsafe class HardwareDeviceCache {
		static readonly object sync = new();
		static readonly Dictionary<AVHWDeviceType, IntPtr> devices = new();

		/// <summary>Number of device contexts created so far (diagnostics and tests).</summary>
		internal static int CreatedCount { get; private set; }

		/// <summary>
		/// A new reference to the shared device context for <paramref name="type"/>; the caller
		/// owns the reference (assign it to <c>AVCodecContext.hw_device_ctx</c>, which
		/// <c>avcodec_free_context</c> unreferences). Throws like
		/// <c>av_hwdevice_ctx_create</c> when the device cannot be created.
		/// </summary>
		internal static AVBufferRef* GetReference(AVHWDeviceType type) {
			lock (sync) {
				if (!devices.TryGetValue(type, out IntPtr shared)) {
					AVBufferRef* created = null;
					ffmpeg.av_hwdevice_ctx_create(&created, type, null, null, 0).ThrowExceptionIfError();
					shared = (IntPtr)created;
					devices[type] = shared;
					CreatedCount++;
				}
				AVBufferRef* reference = ffmpeg.av_buffer_ref((AVBufferRef*)shared);
				if (reference == null)
					throw new FFInvalidExitCodeException("Failed to reference the shared hardware device context.");
				return reference;
			}
		}
	}
}
