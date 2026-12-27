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
using VDF.Core.Utils;
using static VDF.Core.FFTools.DecodeWorker.DecodeWorkerProtocol;

namespace VDF.Core.FFTools.DecodeWorker {
	internal enum WorkerOutcome {
		/// <summary>The worker answered; the payload is its result.</summary>
		Completed,
		/// <summary>The worker process died mid-request — a native crash on this file.</summary>
		Crashed,
		/// <summary>The worker went silent past the request's budget and was killed.</summary>
		TimedOut,
		/// <summary>The caller's token fired; the worker was killed.</summary>
		Canceled,
		/// <summary>No worker could be started; the caller decodes in process mode.</summary>
		Unavailable,
	}

	/// <summary>
	/// One decode worker process. Serves one request at a time (the pool hands it to a single
	/// caller). Any I/O failure marks it dead; the pool then starts a replacement.
	/// </summary>
	internal sealed class DecodeWorkerClient : IDisposable {
		readonly Process process;
		readonly BinaryWriter writer;
		readonly BinaryReader reader;
		readonly Queue<string> stderrTail = new();
		volatile bool dead;

		internal bool IsDead => dead || process.HasExited;
		internal int ProcessId { get; }

		DecodeWorkerClient(Process process) {
			this.process = process;
			ProcessId = process.Id;
			writer = new BinaryWriter(process.StandardInput.BaseStream);
			reader = new BinaryReader(process.StandardOutput.BaseStream);
			process.ErrorDataReceived += (_, e) => {
				if (string.IsNullOrEmpty(e.Data))
					return;
				lock (stderrTail) {
					stderrTail.Enqueue(e.Data);
					while (stderrTail.Count > 20)
						stderrTail.Dequeue();
				}
			};
			process.BeginErrorReadLine();
		}

		/// <summary>Starts a worker and waits for its handshake. Null (with a reason) when that fails.</summary>
		internal static DecodeWorkerClient? Start(ProcessStartInfo psi, TimeSpan handshakeTimeout, out string? error) {
			error = null;
			psi.UseShellExecute = false;
			psi.CreateNoWindow = true;
			psi.RedirectStandardInput = true;
			psi.RedirectStandardOutput = true;
			psi.RedirectStandardError = true;
			FFToolsUtils.DieWithVdf(psi);
			Process? process = null;
			try {
				process = Process.Start(psi);
				if (process == null) {
					error = "the worker process did not start";
					return null;
				}
				// Other programs go first, as they do before VDF itself during a scan. Not Idle, like the
				// FFmpeg program: a worker has time limits, and gets no second run at a higher priority.
				FFToolsUtils.SetChildPriority(process, ProcessPriorityClass.BelowNormal);
				var client = new DecodeWorkerClient(process);
				bool timedOut = false;
				using (new Timer(_ => { timedOut = true; client.Kill(); }, null, handshakeTimeout, Timeout.InfiniteTimeSpan)) {
					try {
						uint magic = client.reader.ReadUInt32();
						int version = client.reader.ReadInt32();
						bool nativeAvailable = client.reader.ReadBoolean();
						if (magic != HelloMagic || version != ProtocolVersion)
							error = $"unexpected handshake (magic {magic:X8}, version {version})";
						else if (!nativeAvailable)
							error = "the worker cannot load the FFmpeg libraries";
					}
					catch (Exception e) when (e is IOException or EndOfStreamException or ObjectDisposedException) {
						error = timedOut ? "no handshake within " + handshakeTimeout.TotalSeconds + " s" : "the worker exited during startup" + client.DescribeExit();
					}
				}
				if (error != null) {
					client.Dispose();
					return null;
				}
				return client;
			}
			catch (Exception e) {
				error = e.Message;
				try { process?.Kill(); } catch { }
				process?.Dispose();
				return null;
			}
		}

		/// <summary>
		/// Sends one request and reads frames until its result. Log frames are re-raised in this
		/// process, progress frames go to <paramref name="onProgress"/>. <paramref name="idleTimeout"/>
		/// is the longest silence tolerated between frames; past it the worker is killed.
		/// </summary>
		internal T? Run<T>(Action<BinaryWriter> writeRequest, Func<BinaryReader, T> readResult, TimeSpan idleTimeout,
			Action<double>? onProgress, CancellationToken cancellationToken, out WorkerOutcome outcome) {
			bool timedOut = false, canceled = false;
			using var watchdog = new Timer(_ => { timedOut = true; Kill(); }, null, idleTimeout, Timeout.InfiniteTimeSpan);
			using var registration = cancellationToken.Register(() => { canceled = true; Kill(); });
			try {
				writeRequest(writer);
				writer.Flush();
				while (true) {
					var kind = (FrameKind)reader.ReadByte();
					watchdog.Change(idleTimeout, Timeout.InfiniteTimeSpan);
					switch (kind) {
					case FrameKind.Log:
						var severity = (LogSeverity)reader.ReadInt32();
						string message = reader.ReadString();
						if (severity == LogSeverity.Error) Logger.Instance.Error(message);
						else if (severity == LogSeverity.Warning) Logger.Instance.Warn(message);
						else Logger.Instance.Info(message);
						break;
					case FrameKind.Progress:
						// Read before the null check: "onProgress?.Invoke(reader.ReadDouble())" does not
						// read at all without a listener, and the value was then taken for the next frame.
						double progress = reader.ReadDouble();
						onProgress?.Invoke(progress);
						break;
					case FrameKind.Result:
						T result = readResult(reader);
						outcome = WorkerOutcome.Completed;
						return result;
					default:
						throw new InvalidDataException($"Unknown decode worker frame {(byte)kind}.");
					}
				}
			}
			catch (Exception e) when (e is IOException or EndOfStreamException or ObjectDisposedException or InvalidDataException) {
				dead = true;
				Kill();
				outcome = canceled ? WorkerOutcome.Canceled : timedOut ? WorkerOutcome.TimedOut : WorkerOutcome.Crashed;
				return default;
			}
		}

		/// <summary>Exit code and the last stderr lines of a dead worker, for the log.</summary>
		internal string DescribeExit() {
			string exit = string.Empty;
			try {
				if (process.WaitForExit(2000))
					exit = $" (exit code {process.ExitCode})";
			}
			catch { }
			string[] tail;
			lock (stderrTail)
				tail = stderrTail.ToArray();
			return tail.Length == 0 ? exit : $"{exit}: {string.Join(" | ", tail)}";
		}

		void Kill() {
			dead = true;
			try { process.Kill(entireProcessTree: true); } catch { }
		}

		public void Dispose() {
			dead = true;
			// Closing stdin ends the worker loop; kill whatever does not exit promptly.
			try { process.StandardInput.Close(); } catch { }
			try {
				if (!process.WaitForExit(2000))
					process.Kill(entireProcessTree: true);
			}
			catch { }
			process.Dispose();
		}
	}
}
