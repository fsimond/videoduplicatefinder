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

using MemoryPack;
using VDF.Core.FFTools.FFmpegNative;
using VDF.Core.Utils;
using static VDF.Core.FFTools.DecodeWorker.DecodeWorkerProtocol;

namespace VDF.Core.FFTools.DecodeWorker {
	/// <summary>
	/// The decode worker: a VDF executable started with <see cref="DecodeWorkerProtocol.WorkerArgument"/>
	/// runs the native FFmpeg work (probe + frame sampling, audio fingerprints, thumbnails, image
	/// gray bytes) on behalf of the main process. A native crash inside FFmpeg (#861/#863) then
	/// ends only this process; the main process quarantines the file and starts a new worker.
	/// Every frontend calls <see cref="TryRun"/> first thing in Main.
	/// </summary>
	public static class DecodeWorkerHost {
		/// <summary>
		/// Runs the worker loop when <paramref name="args"/> asks for it and returns true with
		/// the process exit code; returns false (and does nothing) otherwise.
		/// </summary>
		public static bool TryRun(string[] args, out int exitCode) {
			exitCode = 0;
			if (args.Length == 0 || args[0] != WorkerArgument)
				return false;
			exitCode = Run(Console.OpenStandardInput(), Console.OpenStandardOutput());
			return true;
		}

		internal static int Run(Stream input, Stream output) {
			MemoryPackRegistration.Register();
			var reader = new BinaryReader(input);
			var writer = new BinaryWriter(output);
			object writeLock = new();

			// The main process owns log.txt and the log view: forward entries instead of
			// appending to the file from several processes.
			void Forward(LogEntry entry) {
				lock (writeLock) {
					try {
						writer.Write((byte)FrameKind.Log);
						writer.Write((int)entry.Severity);
						writer.Write(entry.Message);
						writer.Flush();
					}
					catch (Exception) { /* client gone; the read loop ends next */ }
				}
			}
			// Handshake first: nothing may reach stdout before it. Whatever loading the
			// libraries logs still lands in log.txt directly.
			bool nativeAvailable = FFmpegHelper.CanLoadNativeLibraries;
			if (nativeAvailable)
				FfmpegEngine.UseNativeBinding = true;
			writer.Write(HelloMagic);
			writer.Write(ProtocolVersion);
			writer.Write(nativeAvailable);
			writer.Flush();

			bool fileOutput = Logger.FileOutputEnabled;
			Logger.FileOutputEnabled = false;
			Logger.Instance.LogEntryAdded += Forward;
			try {
				return Serve(input, reader, writer, writeLock);
			}
			finally {
				Logger.Instance.LogEntryAdded -= Forward;
				Logger.FileOutputEnabled = fileOutput;
			}
		}

		static int Serve(Stream input, BinaryReader reader, BinaryWriter writer, object writeLock) {
			while (true) {
				int kind;
				try {
					kind = input.ReadByte();
				}
				catch (IOException) {
					return 0;
				}
				if (kind < 0)
					return 0; // stdin closed: the main process is done with this worker

				try {
					switch ((RequestKind)kind) {
					case RequestKind.ProbeAndSample:
						HandleProbeAndSample(reader, writer, writeLock);
						break;
					case RequestKind.AudioFingerprint:
						HandleAudio(reader, writer, writeLock);
						break;
					case RequestKind.Thumbnail:
						HandleThumbnail(reader, writer, writeLock);
						break;
					case RequestKind.ImageGray:
						HandleImage(reader, writer, writeLock);
						break;
					case RequestKind.CrashForTest:
						Environment.FailFast("Decode worker crash requested by a test.");
						return 1;
					default:
						return 2; // protocol mismatch: let the client see a dead worker
					}
				}
				catch (IOException) { // includes EndOfStreamException: the client is gone
					return 0;
				}
				catch (Exception e) {
					// A bug, not a decode failure (those are handled inside the engine). The
					// half-written reply cannot be completed: exit so the client sees it.
					Logger.Instance.Error($"Decode worker failed: {e}");
					return 3;
				}
			}
		}

		static void WriteResult(BinaryWriter writer, object writeLock, Action<BinaryWriter> payload) {
			lock (writeLock) {
				writer.Write((byte)FrameKind.Result);
				payload(writer);
				writer.Flush();
			}
		}

		/// <summary>Collects the embedding frames the native batch produces, for every position.</summary>
		sealed class CollectingSink : AI.IEmbeddingFrameSink {
			internal readonly List<(double Key, byte[] Rgb)> Frames = new();
			public bool WantsEmbedding(FileEntry entry, double positionKey) => true;
			public void SubmitFrame(FileEntry entry, double positionKey, byte[] rgb224) => Frames.Add((positionKey, rgb224));
		}

		static void HandleProbeAndSample(BinaryReader reader, BinaryWriter writer, object writeLock) {
			DecodeConfig config = DecodeConfig.Read(reader);
			string path = reader.ReadString();
			double maxSamplingDurationSeconds = reader.ReadDouble();
			bool probe = reader.ReadBoolean();
			long durationTicks = reader.ReadInt64(), exactDurationTicks = reader.ReadInt64();
			var positions = new List<float>();
			for (int i = ReadCount(reader); i > 0; i--)
				positions.Add(reader.ReadSingle());
			var cachedKeys = new HashSet<double>();
			for (int i = ReadCount(reader); i > 0; i--)
				cachedKeys.Add(reader.ReadDouble());
			bool wantRgb = reader.ReadBoolean();
			config.Apply();

			var result = new WorkerSampleResult();
			var entry = new FileEntry { _Path = path };
			VideoStreamDecoder? decoder = null;
			try {
				if (probe) {
					decoder = FfmpegEngine.OpenNativeForProbe(path, config.ExtendedLogging, out MediaInfo? info);
					if (decoder == null)
						result.Status = SampleStatus.ProbeFailed;
					else {
						result.MediaInfo = info;
						entry.mediaInfo = info;
					}
				}
				else
					entry.mediaInfo = new MediaInfo {
						Duration = TimeSpan.FromTicks(durationTicks),
						ExactDuration = exactDurationTicks < 0 ? null : TimeSpan.FromTicks(exactDurationTicks),
						Streams = Array.Empty<MediaInfo.StreamInfo>(),
					};

				if (result.Status == SampleStatus.Ok) {
					// Cached positions: present in the dictionary so the batch skips them.
					foreach (double key in cachedKeys)
						entry.grayBytes[key] = null;
					var sink = wantRgb ? new CollectingSink() : null;
					if (!FfmpegEngine.TrySampleNative(entry, positions, maxSamplingDurationSeconds, sink, decoder, out FfmpegErrorCategory category)) {
						result.Status = SampleStatus.SampleFailed;
						result.FailureCategory = category;
					}
					else if (FfmpegEngine.NeedsNextSecondSamples(entry, positions, maxSamplingDurationSeconds)) {
						// As much to decode as before: the time limit starts anew.
						lock (writeLock) {
							writer.Write((byte)FrameKind.Progress);
							writer.Write(0.5d);
							writer.Flush();
						}
						FfmpegEngine.SampleNextSecondNative(entry, positions, maxSamplingDurationSeconds, decoder);
					}
					foreach (var (key, gray) in entry.grayBytes)
						if (!cachedKeys.Contains(key))
							result.Gray.Add((key, gray));
					if (sink != null)
						result.Rgb.AddRange(sink.Frames);
				}
			}
			finally {
				decoder?.Dispose();
			}

			WriteResult(writer, writeLock, w => {
				w.Write((byte)result.Status);
				w.Write((int)result.FailureCategory);
				WriteBytes(w, result.MediaInfo == null ? null : MemoryPackSerializer.Serialize(result.MediaInfo));
				w.Write(result.Gray.Count);
				foreach (var (key, gray) in result.Gray) {
					w.Write(key);
					WriteBytes(w, gray);
				}
				w.Write(result.Rgb.Count);
				foreach (var (key, rgb) in result.Rgb) {
					w.Write(key);
					WriteBytes(w, rgb);
				}
			});
			foreach (var (_, rgb) in result.Rgb)
				AI.FramePool.Shared.Return(rgb);
		}

		static void HandleAudio(BinaryReader reader, BinaryWriter writer, object writeLock) {
			DecodeConfig config = DecodeConfig.Read(reader);
			string path = reader.ReadString();
			var shifts = new int[ReadCount(reader)];
			for (int i = 0; i < shifts.Length; i++)
				shifts[i] = reader.ReadInt32();
			config.Apply();
			uint[][]? fingerprints = ChromaprintEngine.ExtractFingerprints(path, config.ExtendedLogging, shifts, CancellationToken.None, progress => {
				lock (writeLock) {
					writer.Write((byte)FrameKind.Progress);
					writer.Write(progress);
					writer.Flush();
				}
			});
			WriteResult(writer, writeLock, w => {
				w.Write(fingerprints != null);
				if (fingerprints == null)
					return;
				w.Write(fingerprints.Length);
				foreach (uint[] fingerprint in fingerprints) {
					w.Write(fingerprint.Length);
					foreach (uint word in fingerprint)
						w.Write(word);
				}
			});
		}

		static void HandleThumbnail(BinaryReader reader, BinaryWriter writer, object writeLock) {
			DecodeConfig config = DecodeConfig.Read(reader);
			var settings = new FfmpegSettings {
				File = reader.ReadString(),
				Position = TimeSpan.FromTicks(reader.ReadInt64()),
				GrayScale = reader.ReadByte(),
				Fullsize = reader.ReadByte(),
				MaxWidth = reader.ReadInt32(),
				JpegQuality = reader.ReadInt32(),
				SoftwareDecodeOnly = reader.ReadBoolean(),
				Rgb224 = reader.ReadBoolean(),
			};
			config.Apply();
			// Native first, the FFmpeg process as fallback — the full GetThumbnail chain.
			byte[]? bytes = FfmpegEngine.GetThumbnail(settings, config.ExtendedLogging, out bool timedOut);
			WriteResult(writer, writeLock, w => {
				w.Write(timedOut);
				WriteBytes(w, bytes);
			});
		}

		static void HandleImage(BinaryReader reader, BinaryWriter writer, object writeLock) {
			DecodeConfig config = DecodeConfig.Read(reader);
			string path = reader.ReadString();
			config.Apply();
			bool ok = FfmpegEngine.TryGetImageInfoAndGrayBytes(path, out byte[]? gray, out int width, out int height, config.ExtendedLogging);
			WriteResult(writer, writeLock, w => {
				w.Write(ok);
				WriteBytes(w, gray);
				w.Write(width);
				w.Write(height);
			});
		}
	}
}
