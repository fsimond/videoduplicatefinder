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

using System.Text.Json;
using VDF.Core;
using VDF.Core.ViewModels;

namespace VDF.CLI.Commands {
	/// <summary>Drives ScanEngine operations and bridges the async-void/event API to awaitable Tasks.</summary>
	internal static class ScanRunner {
		/// <summary>Runs StartSearch() then StartCompare() (the full pipeline).</summary>
		internal static async Task<HashSet<DuplicateItem>> RunScanAndCompareAsync(ScanEngine engine, CancellationToken ct) {
			await RunSearchAsync(engine, ct, compareFollows: true);
			return await RunCompareAsync(engine, ct);
		}

		/// <summary>
		/// Headless first-use download of the AI components (ONNX Runtime + model) when an
		/// AI option is enabled — the CLI counterpart of the GUI's download prompt. Must run
		/// before StartSearch, whose PrepareSearch fails fast on missing components.
		/// </summary>
		internal static async Task EnsureAiComponentsAsync(VDF.Core.Settings settings, CancellationToken ct) {
			if (!settings.NeedsAiComponents)
				return;
			if (VDF.Core.AI.AiComponents.IsReady)
				return;
			Console.Error.WriteLine($"[scan] Downloading AI components (ONNX Runtime {VDF.Core.AI.AiComponents.RuntimeVersion} + model, ~140 MB) to '{VDF.Core.AI.AiComponents.AiFolder}'...");
			// One line per ~5 MB, not per chunk — CI logs stay readable. Buckets are
			// per step: the runtime and model download concurrently, and a shared
			// counter would swallow whichever step reaches a bucket second.
			var lastReported = new System.Collections.Concurrent.ConcurrentDictionary<string, long>();
			var progress = new Progress<VDF.Core.AI.AiDownloadProgress>(p => {
				long bucket = p.BytesDone / (5 * 1024 * 1024);
				if (lastReported.TryGetValue(p.Step, out long prev) && prev == bucket) return;
				lastReported[p.Step] = bucket;
				Console.Error.WriteLine($"[scan]   {p.Step}: {p.BytesDone / (1024 * 1024)} MB{(p.BytesTotal.HasValue ? $" / {p.BytesTotal.Value / (1024 * 1024)} MB" : string.Empty)}");
			});
			await VDF.Core.AI.AiComponents.DownloadAsync(progress, ct);
			Console.Error.WriteLine("[scan] AI components ready.");
		}

		/// <summary>How the native-binding check looks for FFmpeg libraries of another version; tests swap it.</summary>
		internal static Func<VDF.Core.FFTools.FFmpegNative.NativeLibraryMismatch?> FindNativeMismatch =
			VDF.Core.FFTools.FFmpegNative.NativeLibraryVersions.FindMismatch;

		/// <summary>
		/// What to print before a scan that wants FFmpeg's libraries but cannot use them, because they
		/// are missing or another version (typically an FFmpeg 8 left from before VDF moved to FFmpeg 9).
		/// Asked for with --native-ffmpeg, that is an error to stop with; by default the FFmpeg program
		/// steps in. Null when all is well.
		/// </summary>
		internal static string? NativeFfmpegProblem(VDF.Core.Settings settings, bool askedFor) {
			if (!settings.UseNativeFfmpegBinding)
				return null;
			var mismatch = FindNativeMismatch();
			if (mismatch == null && ScanEngine.NativeFFmpegExists)
				return null;
			string reason = mismatch != null
				? VDF.Core.FFTools.FFmpegNative.FFmpegHelper.DescribeMismatch(mismatch)
				: $"FFmpeg's libraries were not found ({string.Join(", ", VDF.Core.FFTools.FFmpegNative.FFmpegHelper.GenerateLibraryFileNames())}).";
			string libraries = $"the {VDF.Core.FFTools.FFmpegNative.NativeLibraryVersions.Needed} shared libraries next to vdf-cli (Windows and Linux: the gpl-shared build from " +
				"https://github.com/BtbN/FFmpeg-Builds/releases; macOS: brew upgrade ffmpeg)";
			return askedFor
				? $"Error: {reason}{Environment.NewLine}Install {libraries}, or run without --native-ffmpeg."
				: $"[scan] {reason} The scan starts the FFmpeg program for every frame instead, which often takes several times as long.{Environment.NewLine}" +
					$"[scan] To change that, install {libraries}. --native-ffmpeg false hides this message.";
		}

		/// <summary>Prints what is missing of FFmpeg, if anything. False when the scan cannot start without it.</summary>
		internal static bool CheckFfmpeg(VDF.Core.Settings settings, System.CommandLine.ParseResult parseResult) {
			bool askedFor = parseResult.GetResult(SharedOptions.NativeFfmpeg) is { Implicit: false };
			string? problem = NativeFfmpegProblem(settings, askedFor);
			bool canStart = problem == null || !askedFor;
			if (canStart && !(ScanEngine.CanDecode(settings.UseNativeFfmpegBinding) && ScanEngine.FFprobeExists)) {
				problem = "Error: FFmpeg was not found. Put ffmpeg and ffprobe next to vdf-cli or in a folder on the PATH.";
				canStart = false;
			}
			if (problem != null)
				Console.Error.WriteLine(problem);
			return canStart;
		}

		/// <summary>The error to print when the database folder does not exist, null when all is well.</summary>
		internal static string? DatabaseFolderProblem(string? folder) =>
			VDF.Core.Utils.CoreUtils.IsDatabaseFolderMissing(folder)
				? $"Error: the database folder '{folder}' does not exist. Connect its drive, or create the folder first."
				: null;

		/// <summary>Runs StartSearch() only (enumerate files and build hashes).</summary>
		/// <param name="compareFollows">True when <see cref="RunCompareAsync"/> runs right after: audio
		/// fingerprints then wait for the compare, which needs them only for partial-clip candidates.</param>
		internal static async Task RunSearchAsync(ScanEngine engine, CancellationToken ct, bool compareFollows = false) {
			var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

			engine.BuildingHashesDone += OnDone;
			engine.ScanAborted += OnAborted;

			// searchAndCompare:false — the CLI drives comparison as a separate awaitable step
			// (RunCompareAsync). Letting StartSearch auto-chain into StartCompare would run the
			// comparison twice, and the two concurrent SaveDatabase calls crash on the temp
			// database file (#803).
			ct.ThrowIfCancellationRequested();
			engine.StartSearch(searchAndCompare: false, compareFollows: compareFollows);
			// ScanAborted ends the wait: by then the finished files are saved.
			using (ct.Register(engine.Stop))
				await tcs.Task;

			engine.BuildingHashesDone -= OnDone;
			engine.ScanAborted -= OnAborted;

			void OnDone(object? s, EventArgs e) => tcs.TrySetResult();
			void OnAborted(object? s, EventArgs e) => tcs.TrySetCanceled();
		}

		/// <summary>Runs StartCompare() only (assumes database already populated by a prior scan).</summary>
		internal static async Task<HashSet<DuplicateItem>> RunCompareAsync(ScanEngine engine, CancellationToken ct) {
			var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

			engine.ScanDone += OnDone;
			engine.ScanAborted += OnAborted;

			ct.ThrowIfCancellationRequested();
			engine.StartCompare();
			using (ct.Register(engine.Stop))
				await tcs.Task;

			engine.ScanDone -= OnDone;
			engine.ScanAborted -= OnAborted;

			return engine.Duplicates;

			void OnDone(object? s, EventArgs e) => tcs.TrySetResult();
			void OnAborted(object? s, EventArgs e) => tcs.TrySetCanceled();
		}

		internal static void WireProgress(ScanEngine engine) {
			string? printed = null;
			void PrintDatabaseRepair() {
				if (VDF.Core.Utils.DatabaseUtils.LoadProblem is { } problem && problem != printed)
					Console.Error.WriteLine($"[scan] {printed = problem}");
			}

			engine.FilesEnumerated += (_, _) => {
				PrintDatabaseRepair();
				Console.Error.WriteLine("[scan] File enumeration complete.");
			};

			engine.BuildingHashesDone += (_, _) =>
				Console.Error.WriteLine("[scan] Hashing complete.");

			engine.Progress += (_, e) => {
				int pct = e.MaxPosition > 0 ? (int)(100L * e.CurrentPosition / e.MaxPosition) : 0;
				string eta = e.Remaining == TimeSpan.Zero ? "..." : e.Remaining.ToString(@"m\mss\s");
				string stage = string.IsNullOrEmpty(e.CurrentStage)
					? string.Empty
					: e.StageMax > 0 ? $"  ({e.CurrentStage} {e.StageCurrent}/{e.StageMax})" : $"  ({e.CurrentStage})";
				Console.Error.Write($"\r[{pct,3}%] {e.CurrentPosition}/{e.MaxPosition}  ETA {eta}  {TruncatePath(e.CurrentFile, 60)}{stage}    ");
			};

			engine.ScanDone += (_, _) => {
				Console.Error.WriteLine();
				PrintDatabaseRepair();
				Console.Error.WriteLine("[scan] Comparison complete.");
			};

			engine.ScanAborted += (_, _) => {
				Console.Error.WriteLine();
				Console.Error.WriteLine(engine.AbortReason is { } reason ? $"[scan] Aborted. {reason}" : "[scan] Aborted.");
			};
		}


		internal static Settings LoadOrCreateSettings(FileInfo? settingsFile) {
			if (settingsFile == null || !settingsFile.Exists)
				return new Settings();

			try {
				var json = File.ReadAllText(settingsFile.FullName);
				return JsonSerializer.Deserialize(json, VDF.Core.Utils.CoreJsonContext.Default.Settings) ?? new Settings();
			}
			catch (Exception ex) {
				Console.Error.WriteLine($"Warning: could not load settings file '{settingsFile.FullName}': {ex.Message}");
				return new Settings();
			}
		}

		static string TruncatePath(string path, int maxLen) {
			if (path.Length <= maxLen) return path;
			return "..." + path[^(maxLen - 3)..];
		}
	}
}
