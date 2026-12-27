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

namespace VDF.Core.FFTools.DecodeWorker {
	/// <summary>
	/// Wire format between VDF and its decode worker processes: little-endian
	/// <see cref="BinaryWriter"/> primitives over the worker's stdin/stdout. The client
	/// writes one request (kind byte, <see cref="DecodeConfig"/>, payload) and reads frames
	/// until the result frame; the worker answers one request at a time.
	/// </summary>
	internal static class DecodeWorkerProtocol {
		/// <summary>First argument that turns a VDF executable into a decode worker.</summary>
		internal const string WorkerArgument = "--vdf-decode-worker";
		internal const uint HelloMagic = 0x57464456; // "VDFW"
		/// <summary>Bumped on any incompatible change; client and worker are the same build anyway.</summary>
		internal const int ProtocolVersion = 5;

		internal enum RequestKind : byte {
			ProbeAndSample = 1,
			AudioFingerprint = 2,
			Thumbnail = 3,
			ImageGray = 4,
			/// <summary>Test hook: the worker terminates as abruptly as a native crash.</summary>
			CrashForTest = 250,
		}

		internal enum FrameKind : byte {
			Log = 1,
			Progress = 2,
			Result = 3,
		}

		internal enum SampleStatus : byte {
			Ok = 0,
			/// <summary>The file could not be opened natively; nothing was probed or sampled.</summary>
			ProbeFailed = 1,
			/// <summary>Media info is valid (when requested) but the native sampling failed; frames may be partial.</summary>
			SampleFailed = 2,
		}

		internal static void WriteBytes(BinaryWriter writer, byte[]? bytes) {
			if (bytes == null) {
				writer.Write(-1);
				return;
			}
			writer.Write(bytes.Length);
			writer.Write(bytes);
		}

		/// <summary>Upper bound for one payload; anything larger means a corrupt stream.</summary>
		const int MaxPayloadBytes = 256 * 1024 * 1024;

		internal static byte[]? ReadBytes(BinaryReader reader) {
			int length = reader.ReadInt32();
			if (length < 0)
				return null;
			if (length > MaxPayloadBytes)
				throw new InvalidDataException($"Decode worker payload of {length} bytes is out of range.");
			byte[] bytes = reader.ReadBytes(length);
			if (bytes.Length != length)
				throw new EndOfStreamException();
			return bytes;
		}

		internal static int ReadCount(BinaryReader reader, int max = 1_000_000) {
			int count = reader.ReadInt32();
			if (count < 0 || count > max)
				throw new InvalidDataException($"Decode worker count {count} is out of range.");
			return count;
		}
	}

	/// <summary>
	/// The FFmpeg engine statics a request runs with, sent along with every request, and
	/// <paramref name="FilesAtOnce"/>: how many requests share the processor at the moment, this one included.
	/// </summary>
	internal readonly record struct DecodeConfig(FFHardwareAccelerationMode HardwareAcceleration, string CustomArguments, bool FastAnalysisDecode, bool ExtendedLogging, int FilesAtOnce) {
		internal static DecodeConfig Current(bool extendedLogging, int filesAtOnce) =>
			new(FfmpegEngine.HardwareAccelerationMode, FfmpegEngine.CustomFFArguments ?? string.Empty, FfmpegEngine.FastAnalysisDecode, extendedLogging, filesAtOnce);

		internal void Write(BinaryWriter writer) {
			writer.Write((int)HardwareAcceleration);
			writer.Write(CustomArguments);
			writer.Write(FastAnalysisDecode);
			writer.Write(ExtendedLogging);
			writer.Write(FilesAtOnce);
		}

		internal static DecodeConfig Read(BinaryReader reader) =>
			new((FFHardwareAccelerationMode)reader.ReadInt32(), reader.ReadString(), reader.ReadBoolean(), reader.ReadBoolean(), reader.ReadInt32());

		/// <summary>Applies the configuration to this (worker) process.</summary>
		internal void Apply() {
			FfmpegEngine.HardwareAccelerationMode = HardwareAcceleration;
			FfmpegEngine.CustomFFArguments = CustomArguments;
			FfmpegEngine.FastAnalysisDecode = FastAnalysisDecode;
			FFmpegNative.VideoStreamDecoder.FilesInAllWorkers = FilesAtOnce;
		}
	}

	/// <summary>Result of a probe-and-sample request.</summary>
	internal sealed class WorkerSampleResult {
		internal DecodeWorkerProtocol.SampleStatus Status;
		internal FfmpegErrorCategory FailureCategory;
		internal MediaInfo? MediaInfo;
		/// <summary>Newly decoded gray frames by position key (null value: decode failed there).</summary>
		internal List<(double Key, byte[]? Gray)> Gray = new();
		/// <summary>224x224 RGB24 embedding frames by position key, when requested.</summary>
		internal List<(double Key, byte[] Rgb)> Rgb = new();
	}
}
