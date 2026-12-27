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

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using MemoryPack;
using VDF.Core.FFTools.FFmpegNative;
using VDF.Core.Utils;
using static VDF.Core.FFTools.DecodeWorker.DecodeWorkerProtocol;

namespace VDF.Core.FFTools.DecodeWorker {
	/// <summary>
	/// Decode worker processes for native FFmpeg work, so that a native crash in a decoder costs
	/// one worker and one file instead of the whole application (#861/#863). Each concurrent
	/// request rents an idle worker or starts a new one; workers are reused across files, so
	/// the per-file cost stays that of the native binding, not of a process launch. A worker that
	/// crashes or hangs is discarded and replaced by the next request. When no worker can be
	/// started the pool reports <see cref="WorkerOutcome.Unavailable"/> once per scan and callers
	/// decode through the FFmpeg process instead.
	/// </summary>
	public sealed class DecodeWorkerPool : IDisposable {
		static string? launcherFile;
		static string[] launcherArgs = Array.Empty<string>();
		static DecodeWorkerPool? shared;
		static readonly object sharedLock = new();

		/// <summary>Whether the host told the pool how to start a worker (see <see cref="UseCurrentExecutable"/>).</summary>
		public static bool IsSupported => launcherFile != null;

		/// <summary>
		/// Workers are this process's own executable started with the worker argument. Call from
		/// a frontend whose Main runs <see cref="DecodeWorkerHost.TryRun"/> first.
		/// </summary>
		public static void UseCurrentExecutable() {
			string? processPath = Environment.ProcessPath;
			if (string.IsNullOrEmpty(processPath))
				return;
			// Framework-dependent "dotnet app.dll": the host needs the entry assembly first.
			// (Never the case for the published apps, whose process is the app itself.)
			string name = Path.GetFileNameWithoutExtension(processPath);
			if (name.Equals("dotnet", StringComparison.OrdinalIgnoreCase)) {
				string? entryName = Assembly.GetEntryAssembly()?.GetName().Name;
				string entry = entryName == null ? string.Empty : Path.Combine(AppContext.BaseDirectory, entryName + ".dll");
				if (!File.Exists(entry))
					return;
				ConfigureLauncher(processPath, entry);
				return;
			}
			ConfigureLauncher(processPath);
		}

		/// <summary>
		/// How to start a worker: <paramref name="fileName"/> with <paramref name="args"/> before the
		/// worker argument. Null turns isolation support off.
		/// </summary>
		internal static void ConfigureLauncher(string? fileName, params string[] args) {
			launcherFile = fileName;
			launcherArgs = args;
		}

		internal static DecodeWorkerPool Shared {
			get {
				lock (sharedLock)
					return shared ??= new DecodeWorkerPool();
			}
		}

		readonly ConcurrentBag<DecodeWorkerClient> idle = new();
		volatile bool unavailable;
		int started;
		int active;

		/// <summary>Worker processes started so far (diagnostics and tests).</summary>
		internal int StartedCount => started;

		/// <summary>Lets a new scan try to start workers again after an earlier failure.</summary>
		internal void ResetAvailability() => unavailable = false;

		DecodeWorkerClient? Rent() {
			while (idle.TryTake(out DecodeWorkerClient? client)) {
				if (!client.IsDead)
					return client;
				client.Dispose();
			}
			if (unavailable || launcherFile == null)
				return null;
			var psi = new ProcessStartInfo(launcherFile) { WorkingDirectory = CoreUtils.CurrentFolder };
			foreach (string arg in launcherArgs)
				psi.ArgumentList.Add(arg);
			psi.ArgumentList.Add(WorkerArgument);
			DecodeWorkerClient? started = DecodeWorkerClient.Start(psi, TimeSpan.FromSeconds(20), out string? error);
			if (started == null) {
				if (!unavailable) {
					unavailable = true;
					Logger.Instance.Warn($"Could not start a decode worker ({error}); native FFmpeg work runs through the FFmpeg process instead for this scan.");
				}
				return null;
			}
			Interlocked.Increment(ref this.started);
			return started;
		}

		void Return(DecodeWorkerClient client) {
			if (client.IsDead)
				client.Dispose();
			else
				idle.Add(client);
		}

		/// <summary>Disposes idle workers beyond <paramref name="keep"/> (after a parallel phase).</summary>
		internal void TrimIdle(int keep) {
			while (idle.Count > keep && idle.TryTake(out DecodeWorkerClient? client))
				client.Dispose();
		}

		T? Run<T>(string file, Action<BinaryWriter> writeRequest, Func<BinaryReader, T> readResult, TimeSpan idleTimeout,
			Action<double>? onProgress, CancellationToken cancellationToken, out WorkerOutcome outcome) {
			Interlocked.Increment(ref active);
			try {
				DecodeWorkerClient? client = Rent();
				if (client == null) {
					outcome = WorkerOutcome.Unavailable;
					return default;
				}
				T? result = client.Run(writeRequest, readResult, idleTimeout, onProgress, cancellationToken, out outcome);
				if (outcome is WorkerOutcome.Crashed or WorkerOutcome.TimedOut)
					Logger.Instance.Warn($"Decode worker {client.ProcessId} {(outcome == WorkerOutcome.Crashed ? "crashed" : "stopped responding and was stopped")} while decoding '{file}'{client.DescribeExit()}. A new worker takes over for the next file.");
				Return(client);
				return result;
			}
			finally {
				Interlocked.Decrement(ref active);
			}
		}

		/// <summary>Called when a request is written, after the wait for a new worker: by then the others that start with it are counted.</summary>
		internal DecodeConfig CurrentConfig(bool extendedLogging) => DecodeConfig.Current(extendedLogging, Volatile.Read(ref active));

		/// <summary>
		/// The silence to tolerate from a worker that opens a file and decodes <paramref name="positions"/>
		/// frames: the native decoder's own limit for every position, plus the open. With less, a
		/// worker still reading steadily from slow storage would be killed.
		/// </summary>
		static TimeSpan DecodeBudget(int positions) =>
			TimeSpan.FromSeconds(30) + TimeSpan.FromMilliseconds((double)VideoStreamDecoder.DefaultPositionTimeoutMs * Math.Max(1, positions));

		/// <summary>
		/// Probe (when <paramref name="info"/> is null) and sample <paramref name="positions"/> natively
		/// in a worker, for the next full second as well where <see cref="FileEntry.ForNextFullSecond"/>
		/// applies. <paramref name="cachedKeys"/> are positions already sampled; <paramref name="wantRgb"/>
		/// also returns the 224x224 embedding frame of every position.
		/// </summary>
		internal WorkerSampleResult? ProbeAndSample(string path, MediaInfo? info, List<float> positions,
			double maxSamplingDurationSeconds, IReadOnlyCollection<double> cachedKeys, bool wantRgb, bool extendedLogging, out WorkerOutcome outcome, CancellationToken cancelToken = default) {
			return Run(path, w => {
				w.Write((byte)RequestKind.ProbeAndSample);
				CurrentConfig(extendedLogging).Write(w);
				w.Write(path);
				w.Write(maxSamplingDurationSeconds);
				w.Write(info == null);
				w.Write(info?.Duration.Ticks ?? 0);
				w.Write(info?.ExactDuration?.Ticks ?? -1);
				w.Write(positions.Count);
				foreach (float p in positions)
					w.Write(p);
				w.Write(cachedKeys.Count);
				foreach (double k in cachedKeys)
					w.Write(k);
				w.Write(wantRgb);
			}, r => {
				var result = new WorkerSampleResult {
					Status = (SampleStatus)r.ReadByte(),
					FailureCategory = (FfmpegErrorCategory)r.ReadInt32(),
				};
				byte[]? probed = ReadBytes(r);
				if (probed != null)
					result.MediaInfo = MemoryPackSerializer.Deserialize<MediaInfo>(probed);
				for (int i = ReadCount(r); i > 0; i--)
					result.Gray.Add((r.ReadDouble(), ReadBytes(r)));
				for (int i = ReadCount(r); i > 0; i--) {
					double key = r.ReadDouble();
					if (ReadBytes(r) is { } rgb)
						result.Rgb.Add((key, rgb));
				}
				return result;
			}, DecodeBudget(positions.Count), null, cancelToken, out outcome);
		}

		/// <summary>
		/// Audio fingerprints in a worker, one per entry of <paramref name="shifts"/> (null: no
		/// fingerprint, as <see cref="ChromaprintEngine.ExtractFingerprints"/>).
		/// Long files report progress, which also keeps the watchdog quiet.
		/// </summary>
		internal uint[][]? ExtractAudioFingerprints(string path, int[] shifts, bool extendedLogging, CancellationToken cancellationToken, Action<double>? onProgress, out WorkerOutcome outcome) {
			// The native audio decoder already gives up on a read stalled for 120 s.
			return Run(path, w => {
				w.Write((byte)RequestKind.AudioFingerprint);
				CurrentConfig(extendedLogging).Write(w);
				w.Write(path);
				w.Write(shifts.Length);
				foreach (int shift in shifts)
					w.Write(shift);
			}, r => {
				if (!r.ReadBoolean())
					return null;
				var fingerprints = new uint[ReadCount(r)][];
				for (int k = 0; k < fingerprints.Length; k++) {
					var fingerprint = new uint[ReadCount(r, 100_000_000)];
					for (int i = 0; i < fingerprint.Length; i++)
						fingerprint[i] = r.ReadUInt32();
					fingerprints[k] = fingerprint;
				}
				return fingerprints;
			}, TimeSpan.FromSeconds(300), onProgress, cancellationToken, out outcome);
		}

		/// <summary><see cref="FfmpegEngine.GetThumbnail(FfmpegSettings, bool)"/> (native, then process) in a worker.</summary>
		internal byte[]? GetThumbnail(FfmpegSettings settings, bool extendedLogging, out bool timedOut, out WorkerOutcome outcome, CancellationToken cancelToken = default) {
			// Room for FFmpeg's own time limits as well, should the native decoder fail.
			TimeSpan budget = DecodeBudget(1) + 2 * TimeSpan.FromMilliseconds(FFToolsUtils.FileRunTimeoutMs + FFToolsUtils.FileRetryTimeoutMs);
			var result = Run(settings.File, w => {
				w.Write((byte)RequestKind.Thumbnail);
				CurrentConfig(extendedLogging).Write(w);
				w.Write(settings.File);
				w.Write(settings.Position.Ticks);
				w.Write(settings.GrayScale);
				w.Write(settings.Fullsize);
				w.Write(settings.MaxWidth);
				w.Write(settings.JpegQuality);
				w.Write(settings.SoftwareDecodeOnly);
				w.Write(settings.Rgb224);
			}, r => (TimedOut: r.ReadBoolean(), Bytes: ReadBytes(r)), budget, null, cancelToken, out outcome);
			timedOut = result.TimedOut;
			return result.Bytes;
		}

		/// <summary><see cref="FfmpegEngine.TryGetImageInfoAndGrayBytes"/> (native only) in a worker.</summary>
		internal bool TryGetImageInfoAndGrayBytes(string path, bool extendedLogging, out byte[]? gray, out int width, out int height, out WorkerOutcome outcome, CancellationToken cancelToken = default) {
			var result = Run(path, w => {
				w.Write((byte)RequestKind.ImageGray);
				CurrentConfig(extendedLogging).Write(w);
				w.Write(path);
			}, r => (Ok: r.ReadBoolean(), Gray: ReadBytes(r), Width: r.ReadInt32(), Height: r.ReadInt32()),
				DecodeBudget(1), null, cancelToken, out outcome);
			gray = result.Gray;
			width = result.Width;
			height = result.Height;
			return outcome == WorkerOutcome.Completed && result.Ok;
		}

		/// <summary>Test hook: makes a worker terminate like a native crash.</summary>
		internal WorkerOutcome CrashOneWorkerForTest() {
			Run("(test)", w => w.Write((byte)RequestKind.CrashForTest), r => 0, TimeSpan.FromSeconds(30), null, CancellationToken.None, out WorkerOutcome outcome);
			return outcome;
		}

		public void Dispose() => TrimIdle(0);
	}
}
