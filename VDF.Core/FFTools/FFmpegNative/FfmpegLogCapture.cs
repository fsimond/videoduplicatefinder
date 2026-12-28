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

using System;
using System.Runtime.InteropServices;
using System.Text;
using FFmpeg.AutoGen;

namespace VDF.Core.FFTools.FFmpegNative {
	/// <summary>
	/// Captures FFmpeg's own diagnostic log lines so a native-binding failure can report the
	/// real reason instead of only an opaque <c>av_strerror</c> string.
	///
	/// When VDF decodes through the native binding, FFmpeg's most informative messages
	/// ("Hardware is lacking required capabilities", "moov atom not found", ...) are written to
	/// FFmpeg's internal log and normally discarded — only the generic errno-style return value
	/// survives into the thrown exception. By installing an <c>av_log</c> callback we keep the
	/// last few warning/error lines per thread; <see cref="FfmpegEngine"/> appends them (and a
	/// classified hint, see <see cref="FfmpegErrorClassifier"/>) to the failure it logs.
	///
	/// Every thread that opens files has its own lines, since several files are decoded at once. What
	/// the threads inside a decoder report belongs to the thread that opened it: the decoder leads there
	/// (<see cref="ForDecoder"/>). The callback is global and installed once for the process.
	/// </summary>
	static unsafe class FfmpegLogCapture {
		const int MaxLines = 8;
		const int MaxLineLength = 1024;

		/// <summary>The last lines reported for one thread. The threads of its decoder may add some at the same time.</summary>
		sealed class Lines {
			readonly string[] items = new string[MaxLines];
			int next;  // next write slot
			int count; // valid entries (capped at MaxLines)

			internal void Add(string line) {
				lock (items) {
					items[next] = line;
					next = (next + 1) % MaxLines;
					if (count < MaxLines)
						count++;
				}
			}

			internal void Clear() {
				lock (items)
					next = count = 0;
			}

			public override string ToString() {
				lock (items) {
					int start = (next - count + MaxLines) % MaxLines;
					var sb = new StringBuilder();
					for (int i = 0; i < count; i++) {
						if (sb.Length > 0)
							sb.Append(" | ");
						sb.Append(items[(start + i) % MaxLines]);
					}
					return sb.ToString();
				}
			}
		}

		[ThreadStatic] static Lines? _mine;
		static Lines Mine => _mine ??= new Lines();
		static AVClass* _decoderClass;

		static readonly object _installLock = new();
		static bool _installed;
		// Held for the process lifetime so the GC cannot collect the delegate handed to native code.
		static av_log_set_callback_callback? _callback;

		/// <summary>Installs the log callback once. Cheap (a volatile bool check) after the first call.</summary>
		internal static void EnsureInstalled() {
			if (_installed)
				return;
			lock (_installLock) {
				if (_installed)
					return;
				_decoderClass = ffmpeg.avcodec_get_class();
				_callback = LogCallback;
				ffmpeg.av_log_set_callback(_callback);
				_installed = true;
			}
		}

		/// <summary>Ensures the callback is installed and clears this thread's captured lines.
		/// Call immediately before a native decode attempt so the snapshot reflects only it.</summary>
		internal static void Reset() {
			EnsureInstalled();
			Clear();
		}

		/// <summary>Clears the current thread's captured lines.</summary>
		internal static void Clear() => Mine.Clear();

		/// <summary>
		/// For the <c>opaque</c> field of a decoder that this thread opens: libavcodec copies it to the
		/// decoder's own threads, so their messages find the way to this thread's lines. To be freed
		/// after the decoder.
		/// </summary>
		internal static GCHandle ForDecoder() => GCHandle.Alloc(Mine);

		/// <summary>
		/// Returns the warning/error lines FFmpeg emitted for this thread since the last
		/// <see cref="Clear"/>, oldest first, joined by " | ". Empty when nothing was captured.
		/// </summary>
		internal static string GetRecent() => Mine.ToString();

		/// <summary>
		/// Stores one already-formatted log line, honoring the warning-or-worse level filter.
		/// Split out from the native callback so the ring-buffer behavior is unit testable
		/// without FFmpeg present.
		/// </summary>
		internal static void Record(int level, string? message) => Record(level, message, Mine);

		static void Record(int level, string? message, Lines lines) {
			// Lower numeric level == more severe; keep WARNING/ERROR/FATAL/PANIC, drop INFO and below.
			if (level > ffmpeg.AV_LOG_WARNING)
				return;
			if (string.IsNullOrWhiteSpace(message))
				return;
			string line = message.Trim();
			if (line.Length == 0)
				return;
			lines.Add(line);
		}

		/// <summary>The lines that a message about <paramref name="avcl"/> belongs to.</summary>
		static Lines OwnerOf(void* avcl) {
			if (avcl != null && *(AVClass**)avcl == _decoderClass) {
				void* opaque = ((AVCodecContext*)avcl)->opaque;
				if (opaque != null && GCHandle.FromIntPtr((IntPtr)opaque).Target is Lines lines)
					return lines;
			}
			return Mine;
		}

		static void LogCallback(void* avcl, int level, string fmt, byte* vl) {
			// A log callback must never let an exception propagate back into native code.
			try {
				if (level > ffmpeg.AV_LOG_WARNING)
					return;
				byte* line = stackalloc byte[MaxLineLength];
				int printPrefix = 0;
				ffmpeg.av_log_format_line2(avcl, level, fmt, vl, line, MaxLineLength, &printPrefix);
				Record(level, Marshal.PtrToStringAnsi((IntPtr)line), OwnerOf(avcl));
			}
			catch {
				// Swallow: capturing a diagnostic must not destabilize decoding.
			}
		}
	}
}
