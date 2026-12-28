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

global using System;
global using System.Collections.Concurrent;
global using System.Collections.Generic;
global using System.IO;
global using System.Threading;
global using System.Threading.Tasks;
global using Size = System.Drawing.Size;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text.Json;
using VDF.Core.FFTools;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.Core {
	public sealed partial class ScanEngine {
		public HashSet<DuplicateItem> Duplicates { get; set; } = new HashSet<DuplicateItem>();
		public Settings Settings { get; set; } = new Settings();
		public event EventHandler<ScanProgressSnapshot>? Progress {
			add => progress.Progress += value;
			remove => progress.Progress -= value;
		}
		public event EventHandler? BuildingHashesDone;
		public event EventHandler? ScanDone;
		public event EventHandler? ScanAborted;
		public event EventHandler? ThumbnailsRetrieved;
		public event Action<int, int>? ThumbnailProgress;
		public event EventHandler? FilesEnumerated;

		/// <summary>Encoded placeholder image (PNG/JPEG bytes) shown when thumbnail extraction fails.</summary>
		public byte[]? NoThumbnailImage;

		internal PauseTokenSource pauseTokenSource = new();
		CancellationTokenSource cancelationTokenSource = new();
		// Held while a scan starts or ends, so that a second start, a Pause or a Stop at the same
		// moment sees either the whole scan or none.
		readonly object scanLock = new();
		// The database save a pause started; the scan does not end before it is written.
		Task pauseFlush = Task.CompletedTask;
		internal readonly List<float> positionList = new();
		// The video compare switches from the linear pair loop to duration buckets at this
		// many videos (avoids bucket overhead on small libraries). Internal so tests can
		// drive the bucketed path deliberately.
		internal const int BucketActivationThreshold = 5000;
		// Live only while a scan's hashing phase runs (see StartSearch): receives decoded
		// 224x224 RGB frames and writes int8 embeddings into the union embedding sidecar.
		AI.EmbeddingPipeline? aiEmbeddingPipeline;
		// The union pass's embedding sidecar. Loaded when an AI-enabled scan starts (or
		// lazily for a compare-only run), saved after the hashing phase, and released once
		// the compare snapshots are built — embeddings only occupy memory while needed.
		internal AI.UnionEmbeddingStore? unionEmbeddingStore;

		public ScanEngine() =>
			// Armed and disarmed by the isScanning setter, so an idle engine owns no ticking timer.
			progressHeartbeat = new Timer(_ => HeartbeatTick(), null,
											Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

		// The main process yields CPU to foreground apps while a scan runs, restored the
		// instant scanning ends — hooked on the setter so EVERY exit path (done/abort/stop)
		// restores. BelowNormal only cedes under contention, so an
		// unattended scan still runs at full speed. Best-effort.
		bool isScanning {
			get;
			set {
				if (field == value) return;
				field = value;
				progressHeartbeat.Change(
					value ? progressHeartbeatIntervall : Timeout.InfiniteTimeSpan,
					value ? progressHeartbeatIntervall : Timeout.InfiniteTimeSpan);
				if (!value) {
					progress.ResetWithoutPublish();
				}
				try {
					using var p = Process.GetCurrentProcess();
					p.PriorityClass = value ? ProcessPriorityClass.BelowNormal
											: ProcessPriorityClass.Normal;
				}
				catch { /* priority is a nicety; never let it break a scan */ }
			}
		}
		int scanProgressMaxValue;
		readonly Stopwatch SearchTimer = new();
		public Stopwatch ElapsedTimer = new();
		int processedFiles;
		DateTime startTime = DateTime.Now;
		readonly ScanProgress progress = new(TimeSpan.FromMilliseconds(300));
		// Elapsed and Remaining only ever reach a frontend on a Progress event, and a phase can
		// run for minutes without completing a single file — the partial-clip visual gate decodes
		// frames for a handful of assignments, one slow source stalling the counter. The whole
		// status block (counter, ETA, stage label and clock) then sat frozen while the scan ran
		// on, which reads as a hang (#831). The heartbeat re-sends the last snapshot with a live
		// clock whenever real progress has gone quiet.
		static readonly TimeSpan progressHeartbeatIntervall = TimeSpan.FromMilliseconds(500);
		readonly Timer progressHeartbeat;
		const int maxExcludedLogsPerReason = 5;
		readonly ConcurrentDictionary<string, int> excludedReasonCounts = new();
		readonly ConcurrentDictionary<string, int> excludedReasonLoggedCounts = new();
		// Files whose stored pHash for the comparison position is null. Dedupes the
		// per-pair log spam from #754: one bad file otherwise produces a line per
		// candidate it's compared against (thousands of lines from a handful of files).
		readonly ConcurrentDictionary<string, byte> missingPHashFiles = new(
			CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
		internal DateTime lastCheckpointTime = DateTime.MinValue;
		readonly object checkpointLock = new();
		// Per-drive done/total accounting; non-null only while GatherInfos runs, so progress
		// events of every other phase carry Drives = null and the UI hides the drive rows.
		DriveProgressTracker? driveProgressTracker;
		// True between StartSearch beginning a log session and the chained StartCompare
		// joining it; lets a standalone StartCompare open its own session instead.
		bool compareIsChainedToSearch;
		// Audio fingerprints are decoded from the whole file, so they wait for the compare that
		// follows the scan: by then the visual pass has grouped the full duplicates, and only
		// partial-clip candidates need one (see FingerprintPartialCandidates). Set for the
		// gather pass of such a scan; "pending" hands the work to the next compare.
		bool deferAudioFingerprints;
		internal bool deferredAudioPending;

		string T(string key, params object[] args) =>
			LanguageService.Instance.Get(Settings.LanguageCode, key, args);

		internal void InitProgress(int count, string stage) {
			startTime = DateTime.UtcNow;
			scanProgressMaxValue = count;
			processedFiles = 0;
			lastCheckpointTime = DateTime.UtcNow;
			driveProgressTracker = null; // compare phases re-init progress; they have no per-drive data
			// Publish the new phase's zeroed counters at once. A phase whose first item takes minutes
			// (the visual gate decodes frames off disk) would otherwise leave the previous phase's
			// finished-looking numbers on screen, and leave the heartbeat with nothing to refresh.
			currentStageLabel = stage;
			// Phase-transition memory line: memory reports (#878) never told us WHICH
			// phase ballooned; now every log carries the curve.
			Logger.Instance.Info($"Memory: {CoreUtils.DescribeProcessMemory()}");
			progress.Reset(p => p with {
				Elapsed = ElapsedTimer.Elapsed,
				MaxPosition = count,
				CurrentStage = stage,
			});
		}
		void ResetExcludedLogging() {
			excludedReasonCounts.Clear();
			excludedReasonLoggedCounts.Clear();
		}
		/// <summary>
		/// Worker count for the phases that read media outside the per-drive gathering loop.
		/// The setting's -1 means "all CPU cores" (its tooltip, and the budget
		/// <see cref="DriveScanPlanner.AssignParallelism"/> gives gathering). Passed through as is,
		/// it is ParallelOptions' "unlimited": the partial-clip visual gate's workers block on
		/// FFmpeg, so the thread pool kept adding workers until hundreds of FFmpeg processes
		/// read from a network share at once and nearly all of them timed out. ParallelOptions
		/// rejects 0, which maps the same way.
		/// </summary>
		internal static int ResolveMediaReadParallelism(int configured, int processorCount) =>
			configured <= 0 ? Math.Max(1, processorCount) : configured;

		internal int ParallelDegree => ResolveMediaReadParallelism(Settings.MaxDegreeOfParallelism, Environment.ProcessorCount);

		/// <summary>
		/// Resolves the worker count for the CPU-bound matching phases, independent of
		/// <see cref="Settings.MaxDegreeOfParallelism"/> (a media-READ knob tuned to
		/// storage — throttling it for an HDD must not serialize the compare phase,
		/// and its -1/"unlimited" sentinel is likewise a poor fit for pure CPU work).
		/// A positive configured value is honored up to the logical CPU count;
		/// 0 or negative selects automatic: most of the machine, minus one or two
		/// reserved cores so the UI and the system stay responsive.
		/// </summary>
		internal static int CalculateMatchingParallelism(int configured, int processorCount) {
			processorCount = Math.Max(1, processorCount);
			if (configured > 0)
				return Math.Min(configured, processorCount);

			int reservedProcessors = processorCount >= 8 ? 2 : processorCount >= 2 ? 1 : 0;
			int reserveCap = Math.Max(1, processorCount - reservedProcessors);
			int percentageCap = Math.Max(1, (int)Math.Ceiling(processorCount * 0.80d));
			return Math.Min(reserveCap, percentageCap);
		}

		int MatchingParallelDegree => CalculateMatchingParallelism(Settings.MatchingMaxDegreeOfParallelism, Environment.ProcessorCount);

		// The pHash quorum's requiredMatches is identical for every pair in a scan
		// (sampleCount always equals positionList.Count), so the compare phase precomputes
		// it once here and the per-pair hot path in CheckIfDuplicate reads it instead of
		// re-clamping and re-ceiling on every candidate. Null outside a scan — the direct
		// and diagnostic callers fall back to computing it locally.
		int? matchingRequiredSampleMatches;

		// Status-bar label for the current phase. Empty during per-file analysis (which reports
		// its own sub-stages via ReportStage); set by the compare phases so the UI shows
		// "comparing …" instead of leaving the last analyzed file path on screen, which looked
		// like a frozen analysis.
		string currentStageLabel = string.Empty;
		void LogExcludedFile(FileEntry entry, string reason) {
			if (!Settings.LogExcludedFiles)
				return;
			var totalCount = excludedReasonCounts.AddOrUpdate(reason, 1, (_, count) => count + 1);
			var loggedCount = excludedReasonLoggedCounts.GetOrAdd(reason, 0);
			if (loggedCount >= maxExcludedLogsPerReason)
				return;
			loggedCount = excludedReasonLoggedCounts.AddOrUpdate(reason, 1, (_, count) => count + 1);
			if (loggedCount <= maxExcludedLogsPerReason)
				Logger.Instance.Warn(T("Log.ExcludedFile", entry.Path, reason, totalCount));
		}
		void LogExcludedSummary() {
			if (!Settings.LogExcludedFiles || excludedReasonCounts.IsEmpty)
				return;
			Logger.Instance.Warn(T("Log.ExcludedFilesSummary"));
			foreach (var reason in excludedReasonCounts.OrderBy(x => x.Key, StringComparer.OrdinalIgnoreCase)) {
				var loggedCount = excludedReasonLoggedCounts.TryGetValue(reason.Key, out var value) ? value : 0;
				var suppressedCount = Math.Max(0, reason.Value - loggedCount);
				var suppressionText = suppressedCount > 0 ? T("Log.ExcludedFilesSuppressed", suppressedCount) : string.Empty;
				Logger.Instance.Warn(T("Log.ExcludedFilesSummaryItem", reason.Key, reason.Value, suppressionText));
			}
		}

		/// <summary>
		/// Linear extrapolation of the current phase's remaining time from what it has spent so far.
		/// Clamped at zero: the final item's push has processed == maxPosition, which drove the old
		/// expression negative — rendering as "~0s left" while the phase was still working (#831).
		/// </summary>
		internal static TimeSpan EstimateRemaining(TimeSpan phaseElapsed, int processed, int maxPosition) {
			int remaining = maxPosition - (processed + 1);
			if (remaining <= 0 || processed < 0 || phaseElapsed <= TimeSpan.Zero)
				return TimeSpan.Zero;
			return TimeSpan.FromTicks(phaseElapsed.Ticks * remaining / (processed + 1));
		}

		TimeSpan EstimateRemaining(int processed, int maxPosition) =>
			EstimateRemaining(DateTime.UtcNow.Subtract(startTime), processed, maxPosition);

		/// <summary>
		/// <see cref="progressHeartbeat"/>'s callback. The worker-thread pushes raise Progress inside
		/// the scan task, where StartSearch/StartCompare own the catch; this one runs on a threadpool
		/// thread, where a subscriber's exception would take the process down instead. The clock is
		/// cosmetic — never let it end a scan.
		/// </summary>
		internal void HeartbeatTick() {
			try {
				EmitProgressHeartbeat();
			}
			catch (Exception ex) {
				Logger.Instance.Warn($"Progress heartbeat failed (the scan continues): {ex.Message}");
			}
		}

		/// <summary>
		/// Re-raises the last progress snapshot with a fresh clock and re-estimated remaining time.
		/// Fires off <see cref="progressHeartbeat"/> while a scan is active, and stays quiet while
		/// real progress is already flowing or the scan is paused (Pause stops ElapsedTimer, so the
		/// clock is meant to stand still).
		/// </summary>
		internal void EmitProgressHeartbeat() {
			if (!ElapsedTimer.IsRunning) return; // a late tick must not repaint a finished scan
			progress.Heartbeat(p => p with {
				Elapsed = ElapsedTimer.Elapsed,
				Remaining = EstimateRemaining(p.CurrentPosition, p.MaxPosition),
			});
		}

		// Used by IncrementProgress and to report what's happening to a file
		// mid-processing without advancing the file counter.
		// Throttled to the same cadence for both so a stuck file's last-reported
		// stage (e.g. "sampling frame 2/5") hints at where it froze.
		internal void ReportProgress(string path, string stage, int stageCurrent = 0, int stageMax = 0, bool ignoreInterval = false) {
			progress.Update(p => p with {
				CurrentPosition = processedFiles,
				CurrentFile = path,
				Elapsed = ElapsedTimer.Elapsed,
				Remaining = EstimateRemaining(processedFiles, scanProgressMaxValue),
				CurrentStage = stage,
				StageCurrent = stageCurrent,
				StageMax = stageMax,
				Drives = driveProgressTracker?.Snapshot(),
			}, ignoreInterval);

			TryDatabaseCheckpoint();
		}

		internal void IncrementProgress(string path) {
			// Atomic: workers of all concurrent drive groups increment this counter, and a
			// torn increment would lose the processedFiles == scanProgressMaxValue final push.
			int processed = Interlocked.Increment(ref processedFiles);
			var ignoreInterval = processed == scanProgressMaxValue;
			ReportProgress(path, currentStageLabel, ignoreInterval: ignoreInterval);
		}

		void TryDatabaseCheckpoint() {
			if (Settings.DatabaseCheckpointIntervalMinutes <= 0) return;
			var interval = TimeSpan.FromMinutes(Settings.DatabaseCheckpointIntervalMinutes);
			if (DateTime.UtcNow - lastCheckpointTime < interval) return;
			lock (checkpointLock) {
				// Re-check after acquiring lock to avoid duplicate saves from racing threads
				if (DateTime.UtcNow - lastCheckpointTime < interval) return;
				lastCheckpointTime = DateTime.UtcNow;
				// A checkpoint is best-effort: it runs on a worker thread inside the
				// hashing/compare loops, several of which only catch
				// OperationCanceledException. A failed periodic save must not abort the
				// whole scan — the final end-of-scan save is the one that has to succeed.
				try {
					DatabaseUtils.SaveDatabase();
					Logger.Instance.Info(T("Log.DatabaseCheckpoint", DatabaseUtils.Database.Count));
				}
				catch (Exception ex) {
					Logger.Instance.Warn($"Database checkpoint failed (the scan continues; the final save still runs): {ex}");
				}
			}
		}

		// Explicit flush for a safe suspend point (Pause): persist completed work so the user can
		// close the app while paused and resume later via the fingerprint cache. Shares
		// checkpointLock so it never races a periodic checkpoint or the final save over the temp
		// database file. Best-effort; files finishing during the pause land in the next save.
		void FlushDatabase() {
			lock (checkpointLock) {
				lastCheckpointTime = DateTime.UtcNow;
				try {
					DatabaseUtils.SaveDatabase();
					Logger.Instance.Info("Paused: database flushed — safe to close the app (a later rescan resumes from the cache).");
				}
				catch (Exception ex) {
					Logger.Instance.Warn($"Pause flush failed (the scan continues): {ex}");
				}
			}
		}

		public static bool FFmpegExists => !string.IsNullOrEmpty(FfmpegEngine.FFmpegPath);
		public static bool FFprobeExists => !string.IsNullOrEmpty(FFProbeEngine.FFprobePath);
		public static bool NativeFFmpegExists => FFTools.FFmpegNative.FFmpegHelper.DoFFmpegLibraryFilesExist;
		/// <summary>
		/// Whether a scan has anything to read files with: the FFmpeg program, which also steps in where
		/// FFmpeg's libraries are missing, or else the libraries, if it may use them.
		/// </summary>
		public static bool CanDecode(bool useNativeBinding) => FFmpegExists || useNativeBinding && NativeFFmpegExists;

		/// <param name="searchAndCompare">
		/// When true (GUI/Web default) the search chains straight into <see cref="StartCompare"/>.
		/// Callers that drive the two phases separately — the CLI runs hashing and comparison as
		/// distinct awaitable steps — must pass false, otherwise compare runs twice and the two
		/// concurrent <see cref="DatabaseUtils.SaveDatabase"/> calls race over the temp database
		/// file (#803).
		/// </param>
		/// <param name="compareFollows">
		/// With <paramref name="searchAndCompare"/> false: the caller runs <see cref="StartCompare"/>
		/// right after this search (the CLI's scan-and-compare). Like a chained compare, that lets
		/// the audio fingerprints wait for the compare, which decodes them only for videos that
		/// can still be part of a partial clip. A search on its own (the CLI's scan command)
		/// fingerprints every video, so a later compare-only run has them.
		/// </param>
		public async void StartSearch(bool searchAndCompare = true, bool compareFollows = false) {
			if (!TryBeginScan())
				return;
			try {
				PrepareSearch();
				deferredAudioPending = false;
				deferAudioFingerprints = Settings.EnablePartialClipDetection && (searchAndCompare || compareFollows);
				SearchTimer.Start();
				ElapsedTimer.Start();
				Logger.Instance.BeginSession(T("Log.SessionScan"));
				compareIsChainedToSearch = true;
				Logger.Instance.Info(T("Log.BuildingFileList"));
				await BuildFileList(cancelationTokenSource.Token);
				Logger.Instance.Info(T("Log.FinishedBuildingFileList", SearchTimer.StopGetElapsedAndRestart()));
				FilesEnumerated?.Invoke(this, new EventArgs());
				try {
					if (!cancelationTokenSource.IsCancellationRequested && Settings.UseAiMatching) {
						unionEmbeddingStore = AI.UnionEmbeddingStore.Load();
						aiEmbeddingPipeline = new AI.EmbeddingPipeline(AI.AiComponents.ModelPath, unionEmbeddingStore, cancelationTokenSource.Token);
					}
					Logger.Instance.Info(T("Log.GatheringMediaInfo"));
					if (!cancelationTokenSource.IsCancellationRequested)
						await GatherInfos();
					if (aiEmbeddingPipeline != null) {
						// The bounded queue keeps this drain short, but on a slow CPU a few
						// hundred frames can still be pending — give the wait its own stage.
						InitProgress(1, T("Scan.Stage.AiEmbedding"));
						await aiEmbeddingPipeline.CompleteAsync();
						IncrementProgress(string.Empty);
						Logger.Instance.Info($"AI embeddings computed for this scan: {aiEmbeddingPipeline.EmbeddedCount}");
					}
				}
				finally {
					aiEmbeddingPipeline?.Dispose();
					aiEmbeddingPipeline = null;
					// Persist whatever got embedded — also on cancel/error, the work is
					// expensive. The store stays loaded for the chained compare phase.
					unionEmbeddingStore?.Save(AllDatabasePaths());
				}
				Logger.Instance.Info(T("Log.FinishedGatheringHashes", SearchTimer.StopGetElapsedAndRestart()));
				deferredAudioPending = deferAudioFingerprints && !cancelationTokenSource.IsCancellationRequested;
				deferAudioFingerprints = false;
				// Save before signaling completion: consumers (e.g. the CLI) may treat the
				// event as "done" and exit the process, which previously killed this thread
				// mid-write and left a torn ScannedFiles_new.db behind.
				// Under checkpointLock: a pause-flush runs on a background task and could
				// otherwise still be writing the temp database file when a quick Stop lets
				// the scan reach this save (#803-style race).
				lock (checkpointLock)
					DatabaseUtils.SaveDatabase();
				if (cancelationTokenSource.IsCancellationRequested) {
					AbortScan(new OperationCanceledException());
					return;
				}
				// Search only: the frontend may start the compare from the event.
				if (!searchAndCompare)
					EndScan();
				BuildingHashesDone?.Invoke(this, new EventArgs());
				if (searchAndCompare)
					await Compare();
			}
			catch (Exception ex) {
				AbortScan(ex);
			}
		}

		public async void StartCompare() {
			if (TryBeginScan())
				await Compare();
		}

		/// <summary>
		/// Claims the engine for one scan or compare. Refused while another one runs or still winds
		/// down after a Stop: a scan started in that gap took the files the old one was still reading
		/// for the cause of a crash, marked them as failed and missed their duplicates.
		/// </summary>
		bool TryBeginScan() {
			CancellationTokenSource previous;
			lock (scanLock) {
				if (isScanning) {
					Logger.Instance.Warn("Another scan is still running or stopping, so the new one was not started.");
					return false;
				}
				isScanning = true;
				previous = cancelationTokenSource;
				cancelationTokenSource = new CancellationTokenSource();
				pauseTokenSource = new PauseTokenSource();
			}
			previous.Cancel(); // ends the thumbnail loading of the results this scan replaces
			return true;
		}

		/// <summary>
		/// Frees the engine for the next scan. The event that reports the end is raised after this,
		/// and nothing of the finished scan runs after the event.
		/// </summary>
		void EndScan() {
			lock (scanLock) {
				pauseFlush.Wait(); // the next scan reads the database file
				isScanning = false;
			}
		}

		async Task Compare() {
			try {
				// Standalone compare runs (GUI compare-only rescan, CLI compare command) get
				// their own log session; a compare chained to StartSearch stays in the scan's.
				if (!compareIsChainedToSearch)
					Logger.Instance.BeginSession(T("Log.SessionCompare"));
				compareIsChainedToSearch = false;
				PrepareCompare();
				SearchTimer.Start();
				ElapsedTimer.Start();
				Logger.Instance.Info(T("Log.ScanForDuplicates"));
				if (!cancelationTokenSource.IsCancellationRequested)
					await Task.Run(ScanForDuplicates, cancelationTokenSource.Token);
				AI.DenseEmbeddingStore? coReadStore = null;
				if (!cancelationTokenSource.IsCancellationRequested && Settings.EnablePartialClipDetection)
					coReadStore = await Task.Run(ScanForPartialDuplicates, cancelationTokenSource.Token);
				// After the audio pass: videos it already grouped are excluded, the visual
				// pass only adds pairs audio could not see (no/replaced audio, music-only).
				if (!cancelationTokenSource.IsCancellationRequested && Settings.EnableAiPartialDetection)
					await Task.Run(() => ScanForPartialDuplicatesVisual(coReadStore), cancelationTokenSource.Token);
				if (!cancelationTokenSource.IsCancellationRequested)
					await Task.Run(BackfillTrackLanguages, cancelationTokenSource.Token);
				if (cancelationTokenSource.IsCancellationRequested) {
					// The passes swallow their internal OperationCanceledExceptions, so a
					// Stop pressed during any of them would otherwise fall through to
					// ScanDone and present partial results as a completed scan.
					AbortScan(new OperationCanceledException());
					return;
				}
				SearchTimer.Stop();
				ElapsedTimer.Stop();
				Logger.Instance.Info(T("Log.FinishedScanForDuplicates", SearchTimer.Elapsed));
				await Task.Run(DropSecondPathsToOneFile);
				LogGroupStatistics();
				MarkIncompleteFiles();
				Logger.Instance.Info(T("Log.HighlightingBestResults"));
				HighlightBestMatches();
				// Save before signaling completion — see the matching comments in StartSearch.
				lock (checkpointLock)
					DatabaseUtils.SaveDatabase();
				Logger.Instance.Info(T("Log.ScanDone"));
				EndScan();
				ScanDone?.Invoke(this, new EventArgs());
			}
			catch (Exception ex) {
				AbortScan(ex);
			}
		}

		/// <summary>
		/// Ends a scan that was stopped or whose task died on an exception. StartSearch/StartCompare
		/// are async void, so anything escaping them lands on the UI thread's
		/// SynchronizationContext instead of a caller's catch block: the app survived, but
		/// isScanning stayed true, ScanDone/ScanAborted never fired and Stop had no task
		/// left to cancel — the GUI sat on "Stopping all scan threads..." until the user
		/// killed the process (#821, an OutOfMemoryException during a database checkpoint).
		/// No database save here: after an unknown failure the in-memory database may not
		/// be loaded yet (e.g. PrepareSearch threw), and persisting it would overwrite the
		/// user's good database file with an empty one. Hashing progress is already covered
		/// by the post-hash save and the periodic checkpoints.
		/// </summary>
		void AbortScan(Exception ex) {
			compareIsChainedToSearch = false;
			if (ex is OperationCanceledException)
				Logger.Instance.Info(T("Log.ScanAborted"));
			else
				Logger.Instance.Error($"Scan aborted because of an unexpected error: {ex}");
			SearchTimer.Stop();
			ElapsedTimer.Stop();
			EndScan();
			ScanAborted?.Invoke(this, new EventArgs());
		}

		void PrepareSearch() {
			ResetExcludedLogging();
			//Using VDF.GUI we know fftools exist at this point but VDF.Core might be used in other projects as well
			if (!CanDecode(Settings.UseNativeFfmpegBinding))
				throw new FFNotFoundException("Cannot find FFmpeg");
			if (!FFprobeExists)
				throw new FFNotFoundException("Cannot find FFprobe");
			if (Settings.UseNativeFfmpegBinding && !NativeFFmpegExists)
				Logger.Instance.Info($"FFmpeg's libraries were not found, so this scan starts the FFmpeg program for every frame, which takes longer. {FFTools.FFmpegNative.FFmpegHelper.DescribeExpectedLibraries()}");
			else if (Settings.UseNativeFfmpegBinding && !string.IsNullOrWhiteSpace(Settings.CustomFFArguments))
				Logger.Instance.Info("The custom FFmpeg arguments are only used for files that the native binding cannot read. Turn it off to use them for all files.");
			// Fail fast with an actionable message instead of erroring on every file later.
			if (Settings.NeedsAiComponents)
				AI.AiComponents.EnsureReady();

			ApplyDecodeSettings();
			UseConfiguredDatabaseFolder();
			ScanCrashJournal.Initialize(DatabaseUtils.GetDatabaseFolderPath());
			Duplicates.Clear();
			positionList.Clear();
			ElapsedTimer.Reset();
			SearchTimer.Reset();

			BuildPositionList();
			NormalizeScanPaths();
		}

		void UseConfiguredDatabaseFolder() {
			CoreUtils.ThrowIfDatabaseFolderMissing(Settings.CustomDatabaseFolder);
			DatabaseUtils.CustomDatabaseFolder = Settings.CustomDatabaseFolder;
			DatabaseUtils.InvalidateDatabaseFolder();
		}

		void BuildPositionList() {
			positionList.Clear();
			positionList.AddRange(BuildSamplePositions(Settings.ThumbnailCount));
		}

		/// <summary>
		/// Relative positions (between 0 and 1, both exclusive) of the frames sampled per
		/// video: evenly spaced, never the very first or last frame. The one definition for
		/// the scan, the thumbnail reload, the pair diagnostic and the frontends that show
		/// the sampled frames, so that what is shown is what was compared.
		/// </summary>
		public static List<float> BuildSamplePositions(int thumbnailCount) {
			var positions = new List<float>(Math.Max(0, thumbnailCount));
			float positionCounter = 0f;
			for (int i = 0; i < thumbnailCount; i++) {
				positionCounter += 1.0F / (thumbnailCount + 1);
				positions.Add(positionCounter);
			}
			return positions;
		}

		/// <summary>
		/// FileEntry.Folder is always an absolute path without a trailing separator, but the
		/// include/blacklist entries arrive as typed (CLI flags, Web text fields, JSON settings).
		/// A relative path or trailing slash made the StartsWith inclusion check silently skip
		/// every database entry — scans found 0 duplicates with no hint why (issue #790).
		/// </summary>
		void NormalizeScanPaths() {
			static HashSet<string> Normalize(HashSet<string> paths) {
				var result = new HashSet<string>();
				foreach (var path in paths) {
					string normalized = path;
					try {
						normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
					}
					catch { /* keep the original string if it cannot be resolved */ }
					result.Add(normalized);
				}
				return result;
			}
			Settings.IncludeList = Normalize(Settings.IncludeList);
			Settings.BlackList = Normalize(Settings.BlackList);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		double GetGrayBytesIndex(FileEntry entry, float position) =>
			entry.GetGrayBytesIndex(position, Settings.MaxSamplingDurationSeconds);

		/// <summary>
		/// Keep-set for the AI sidecar caches: every path the scan database knows. Sidecar
		/// records are pruned only when their file left the database entirely — pruning by
		/// the current scan's eligible set would wipe other libraries' expensive embeddings
		/// on every alternating scan.
		/// </summary>
		static HashSet<string> AllDatabasePaths() =>
			DatabaseUtils.Database.Select(e => e.Path).ToHashSet(
				CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

		void PrepareCompare() {
			// Fail fast like PrepareSearch: the visual partial pass constructs the ONNX
			// session at the END of a compare run — without this gate a compare-only run
			// with missing components dies hours in with a raw DllNotFoundException. The
			// union pass only reads cached embeddings at compare time and needs nothing.
			if (Settings.EnableAiPartialDetection)
				AI.AiComponents.EnsureReady();
			// The partial-clip visual gate decodes frames during compare-only runs too.
			ApplyDecodeSettings();
			if (positionList.Count == 0) {
				// Fresh process running compare-only (CLI 'compare' on an existing database):
				// the list is built during PrepareSearch, which never ran here (issue #790).
				BuildPositionList();
			}
			else if (Settings.ThumbnailCount != positionList.Count) {
				throw new Exception("Number of thumbnails can't be changed between quick rescans! Rescan has been aborted.");
			}
			NormalizeScanPaths();
			if (DatabaseUtils.Database.Count == 0) {
				// Also a compare-only concern: the database is normally loaded by
				// StartSearch's BuildFileList, which never ran in this process (issue #790).
				UseConfiguredDatabaseFolder();
				DatabaseUtils.LoadDatabase();
				// The invalid flag is not persisted and defaults to true; it is normally
				// cleared per entry by StartSearch's hashing pass. Without this pass a
				// compare-only run sees every imported entry as invalid (0 files compared).
				foreach (FileEntry entry in DatabaseUtils.Database) {
					entry.invalid = InvalidEntry(entry, out _, out string? reason);
					if (entry.invalid && reason != null)
						LogExcludedFile(entry, reason);
				}
			}

			// #863: a compare-only run (CLI compare, quick rescan) never goes through
			// BuildFileList, so crash breadcrumbs from a previous session stayed uncollected -
			// a file that took the process down inside the partial-clip visual gate was
			// decoded again on the next run and killed it again. Collect them here too;
			// after a full scan in the same session this finds nothing.
			ScanCrashJournal.Initialize(DatabaseUtils.GetDatabaseFolderPath());
			QuarantineCrashSuspects();

			Duplicates.Clear();
			SearchTimer.Reset();
			if (!ElapsedTimer.IsRunning)
				ElapsedTimer.Reset();
		}

		/// <summary>
		/// Decode settings for this run, including whether native decoding is isolated in decode
		/// workers; the crash journal only has work to do while native decoding runs in process.
		/// </summary>
		void ApplyDecodeSettings() {
			FfmpegEngine.ApplyDecodeSettings(Settings);
			ScanCrashJournal.Suspended = !FfmpegEngine.UseNativeBinding;
		}

		/// <summary>
		/// #861: a native access violation (corrupt file inside an FFmpeg library) kills the
		/// process without any managed error path — nothing gets flagged, so every following
		/// scan re-attempts the same file and dies at the same point. If a previous session
		/// left crash breadcrumbs, flag the files that were in flight like a completed
		/// failure: they are skipped from now on (recoverable via the "always retry failed
		/// files" setting) and the log finally names the file that took the app down.
		/// </summary>
		void QuarantineCrashSuspects() {
			List<ScanCrashJournal.Suspect> suspects = ScanCrashJournal.CollectLeftovers();
			// Nothing decodes inside VDF in this run, so these files can do no harm. Most likely they
			// never did: older versions left notes in this mode too, about whatever file they were
			// reading when the computer lost power or VDF was killed.
			if (ScanCrashJournal.Suspended)
				return;
			int flagged = ApplyCrashQuarantine(DatabaseUtils.Database, suspects,
				entry => Logger.Instance.Warn(T("Log.CrashQuarantine", entry.Path)));
			// The breadcrumbs are deleted on collection, so the flags they produced must hit
			// disk now: a compare-only run never saves the database on its own, and losing
			// the flags would re-arm the crash for the following run (#863).
			if (flagged > 0)
				DatabaseUtils.SaveDatabase();
		}

		/// <summary>
		/// Whether an entry still needs an audio-fingerprint extraction pass.
		/// Failed entries carry AudioFingerprintError: crash-quarantined ones (#861) with a
		/// null fingerprint, completed failures with an empty one. Both stay skipped unless
		/// <paramref name="alwaysRetryFailedSampling"/> is on; the empty fingerprint alone
		/// must not block that retry, or a failure could never be undone.
		/// Files known to have no (or a silent) audio track are never retried.
		/// </summary>
		internal static bool NeedsAudioFingerprint(FileEntry entry, bool partialClipDetectionEnabled, bool alwaysRetryFailedSampling) =>
			partialClipDetectionEnabled &&
			!entry.IsImage &&
			!entry.Flags.Has(EntryFlags.NoAudioTrack) &&
			!entry.Flags.Has(EntryFlags.SilentAudioTrack) &&
			(entry.Flags.Has(EntryFlags.AudioFingerprintError)
				? alwaysRetryFailedSampling
				// Empty with no flag explaining it: the error flag was cleared (e.g. in the
				// database editor) without resetting the fingerprint, so extract again.
				: entry.AudioFingerprint is not { Length: > 0 });

		/// <summary>
		/// Whether the partial-clip visual gate must not decode this pair. ThumbnailError marks
		/// files whose frame extraction failed - including files quarantined by the crash
		/// journal after a native decoder crash (#863). Decoding them again would fail again at
		/// best and take the process down at worst; the audio match alone decides for such pairs.
		/// </summary>
		internal static bool PartialVerifyDecodeBlocked(FileEntry source, FileEntry clip) =>
			source.Flags.Has(EntryFlags.ThumbnailError) || clip.Flags.Has(EntryFlags.ThumbnailError);

		/// <summary>
		/// Whether scans leave this file alone because its frames could not be read before. A mark
		/// from an older version (<see cref="EntryFlags.SamplingFailed"/>) does not count, as it may
		/// be wrong, unless native decoding runs inside VDF: the file may be one that crashed it.
		/// </summary>
		internal static bool SkipsFailedSampling(FileEntry entry, bool alwaysRetryFailedSampling) =>
			entry.Flags.Has(EntryFlags.ThumbnailError) && !alwaysRetryFailedSampling &&
			(entry.Flags.Has(EntryFlags.SamplingFailed) || FfmpegEngine.UseNativeBinding);

		/// <summary>
		/// Forgets where a video could not be read, so that the scan tries those positions once more
		/// (<see cref="Settings.AlwaysRetryFailedSampling"/>). A file that is gone keeps the gaps: they
		/// tell that its other frames are all there will be.
		/// </summary>
		void ForgetUnreadablePositions(FileEntry entry) {
			if (entry.IsImage || entry.mediaInfo == null || entry.grayBytes == null)
				return;
			List<double> gaps = positionList.Select(p => GetGrayBytesIndex(entry, p))
				.Where(p => entry.grayBytes.TryGetValue(p, out byte[]? gray) && gray == null).ToList();
			if (gaps.Count > 0 && File.Exists(entry.Path))
				gaps.ForEach(p => entry.grayBytes.Remove(p));
		}

		/// <summary>
		/// The file has all its frames, which settles whatever was held against it before. The marks
		/// used to stay after a successful retry: the file was left out of every comparison, and
		/// "Clean database" deleted it. A file that may have crashed VDF keeps its mark until it was
		/// <paramref name="decoded"/> again without a crash.
		/// </summary>
		void ClearSamplingErrors(FileEntry entry, bool decoded) {
			if (!decoded && FfmpegEngine.UseNativeBinding)
				return;
			entry.Flags.Set(EntryFlags.ThumbnailError | EntryFlags.MetadataError, false);
			// Still needed while the samples for the next full second wait for their second try.
			if (!FfmpegEngine.NeedsNextSecondSamples(entry, positionList, Settings.MaxSamplingDurationSeconds))
				entry.Flags.Set(EntryFlags.SamplingFailed, false);
		}

		/// <summary>Flags every database entry named by a crash suspect; returns how many were flagged.</summary>
		internal static int ApplyCrashQuarantine(IEnumerable<FileEntry> entries,
			IReadOnlyList<ScanCrashJournal.Suspect> suspects, Action<FileEntry>? onQuarantined = null) {
			if (suspects.Count == 0)
				return 0;
			var byPath = new Dictionary<string, string>(
				CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
			foreach (ScanCrashJournal.Suspect suspect in suspects)
				byPath.TryAdd(suspect.Path, suspect.Phase);
			int flagged = 0;
			foreach (FileEntry entry in entries) {
				if (!byPath.TryGetValue(entry.Path, out string? phase))
					continue;
				// Audio crashes only poison the fingerprint pass — the entry's gray bytes
				// are typically fine, so it must stay comparable by video.
				if (phase == ScanCrashJournal.PhaseAudio)
					entry.Flags.Set(EntryFlags.AudioFingerprintError);
				else
					// Sampling, image and partial-verify crashes all poison frame decoding.
					// ThumbnailError also blocks the partial-clip visual gate from decoding
					// the file again (PartialVerifyDecodeBlocked, #863).
					entry.MarkSamplingFailed();
				flagged++;
				onQuarantined?.Invoke(entry);
			}
			return flagged;
		}

		Task BuildFileList(CancellationToken cancellationToken) => Task.Run(() => {

			DatabaseUtils.LoadDatabase();
			QuarantineCrashSuspects();
			if (DatabaseUtils.DbVersion < 2) {
				// Legacy 16x16 gray data cannot produce pHashes — neither the pHash mode
				// nor the combined mode (#842) can run on it.
				Settings.UsePHashing = false;
				Settings.CombineGrayscaleAndPHash = false;
			}

			int oldFileCount = DatabaseUtils.Database.Count;

			// Index existing analysed entries by size so a path-miss below can be checked for being a
			// MOVE (same content fingerprint, old path now gone) and relinked — reusing its analysis
			// instead of re-decoding. Only OsHash-bearing entries are relink targets; keyed by size so
			// we compute the new file's oshash only when a same-size analysed entry exists (zero reads
			// on a fresh scan, where the DB is empty).
			var relinkBySize = new Dictionary<long, List<FileEntry>>();
			foreach (var e in DatabaseUtils.Database)
				if (e.OsHash != null) {
					if (!relinkBySize.TryGetValue(e.FileSize, out var lst))
						relinkBySize[e.FileSize] = lst = new List<FileEntry>();
					lst.Add(e);
				}
			int relinkedCount = 0;

			foreach (string path in Settings.IncludeList) {
				if (cancellationToken.IsCancellationRequested)
					return;
				if (!Directory.Exists(path)) {
					// A disconnected network drive or removed folder would otherwise be
					// skipped without a trace, making the scan look broken (0 files found).
					Logger.Instance.Warn($"Search directory not found or inaccessible, skipping: '{path}'. If this is a network drive, make sure it is connected (or use the \\\\server\\share UNC path instead of a drive letter).");
					continue;
				}

				foreach (FileInfo file in FileUtils.GetFilesRecursive(path, Settings.IgnoreReadOnlyFolders, Settings.IgnoreReparsePoints,
					Settings.IncludeSubDirectories, Settings.IncludeImages, Settings.BlackList.ToList(), cancellationToken)) {
					if (cancellationToken.IsCancellationRequested)
						return;
					FileEntry fEntry;
					try {
						fEntry = new(file);
					}
					catch (Exception e) {
						//https://github.com/0x90d/videoduplicatefinder/issues/237
						Logger.Instance.Warn($"Skipped file '{file}' because of {e}");
						continue;
					}
					if (!DatabaseUtils.Database.TryGetValue(fEntry, out var dbEntry)) {
						// Path not in the DB: either a genuinely new file or one moved/renamed from a
						// path that's now gone. Relink the latter so its analysis survives the move.
						if (TryRelinkMovedFile(fEntry, relinkBySize))
							relinkedCount++;
						else
							DatabaseUtils.Database.Add(fEntry);
					}
					else
						RefreshExistingEntry(fEntry, dbEntry);
				}
			}

			Logger.Instance.Info($"Files in database: {DatabaseUtils.Database.Count:N0} ({DatabaseUtils.Database.Count - oldFileCount:N0} files added)");
			if (relinkedCount > 0)
				Logger.Instance.Info($"Detected {relinkedCount:N0} moved/renamed file(s) — reused existing analysis (no re-decode)");
		});

		// A path that is already in the database: decide whether its cached analysis survives this
		// rescan. Size changed -> content changed -> re-analyze. Same size but timestamps moved is
		// usually a touch/copy/restore or a container-only rewrite with identical bytes, and
		// re-decoding those wastes hours on big libraries — keep the cached analysis when the content
		// fingerprint PROVES the bytes unchanged. Anything unverifiable (either hash missing, file
		// unreadable, or a pre-OsHash entry not yet backfilled) re-analyzes exactly as before.
		internal static void RefreshExistingEntry(FileEntry fEntry, FileEntry dbEntry) {
			if (fEntry.FileSize != dbEntry.FileSize) {
				DatabaseUtils.Database.Remove(dbEntry);
				DatabaseUtils.Database.Add(fEntry);
			}
			else if (fEntry.DateCreated != dbEntry.DateCreated ||
					fEntry.DateModified != dbEntry.DateModified) {
				string? osHash = OsHashUtils.TryCompute(fEntry.Path);
				if (osHash != null && osHash == dbEntry.OsHash) {
					// Same bytes, just re-dated: keep the analysis and refresh the timestamps
					// so the next scan doesn't re-verify.
					dbEntry.DateCreated = fEntry.DateCreated;
					dbEntry.DateModified = fEntry.DateModified;
				}
				else {
					DatabaseUtils.Database.Remove(dbEntry);
					DatabaseUtils.Database.Add(fEntry);
				}
			}
			// Entries of older databases do not know whether their file is a link.
			dbEntry.Flags.Set(EntryFlags.ReparsePoint, fEntry.Flags.Has(EntryFlags.ReparsePoint));
			dbEntry.Flags.Set(EntryFlags.ReparsePointChecked, fEntry.Flags.Has(EntryFlags.ReparsePointChecked));
		}

		// Returns true if fEntry is a moved/renamed version of an existing analysed entry — same size
		// and content fingerprint (oshash), and that entry's recorded path no longer exists — in which
		// case the existing entry is re-keyed to the new path, preserving grayBytes/mediaInfo/PHashes so
		// GatherInfos skips re-decoding it. Ambiguous matches (0 or >1 missing candidates with the same
		// oshash) fall through to "new file" so we never reuse the wrong data.
		internal bool TryRelinkMovedFile(FileEntry fEntry, Dictionary<long, List<FileEntry>> relinkBySize) {
			if (!relinkBySize.TryGetValue(fEntry.FileSize, out var sameSize))
				return false;
			// A move source is an entry whose recorded path is now gone. (A still-present path means it's
			// a copy, not a move — leave it and treat the new path as a new file.)
			List<FileEntry>? missing = null;
			foreach (var c in sameSize)
				if (!File.Exists(c.Path))
					(missing ??= new List<FileEntry>()).Add(c);
			if (missing == null)
				return false;

			string? oshash = OsHashUtils.TryCompute(fEntry.Path);
			if (oshash == null)
				return false;

			FileEntry? match = null;
			foreach (var c in missing)
				if (c.OsHash == oshash) {
					if (match != null)
						return false;   // more than one candidate with this fingerprint -> ambiguous, treat as new
					match = c;
				}
			if (match == null)
				return false;

			// Re-key the surviving entry to the new path. Its analysis rides along untouched; only the
			// path/date/size are refreshed so a later rescan at the new path won't flag it as modified.
			string oldPath = match.Path;
			DatabaseUtils.Database.Remove(match);
			match.Path = fEntry.Path;
			match.DateCreated = fEntry.DateCreated;
			match.DateModified = fEntry.DateModified;
			match.FileSize = fEntry.FileSize;
			DatabaseUtils.Database.Add(match);
			Logger.Instance.Info($"Moved file relinked (analysis reused): '{oldPath}' -> '{match.Path}'");
			return true;
		}

		// Check if entry should be excluded from the scan for any reason
		// Returns true if the entry is invalid (should be excluded)
		internal bool InvalidEntry(FileEntry entry, out bool reportProgress, out string? reason, bool resampleVideo = false) {
			reportProgress = true;
			reason = null;

			if (Settings.IncludeImages == false && entry.IsImage) {
				reason = "image files are disabled";
				return true;
			}
			if (Settings.BlackList.Any(f => IsBlackListed(entry.Folder, f))) {
				reason = "path is in the excluded directories list";
				return true;
			}

			/* Skip non-included file before checking if it exists
			 * This greatly improves performance if the file is on
			 * a disconnected network/mobile drive
			 */
			if (!Settings.ScanAgainstEntireDatabase && !IsInIncludeScope(entry)) {
				reportProgress = false;
				reason = "path is not in the included directories list";
				return true;
			}

			if (entry.Flags.Has(EntryFlags.ManuallyExcluded)) {
				reason = "file has been manually excluded";
				return true;
			}
			if (IsTooDark(entry) && !(resampleVideo && File.Exists(entry.Path))) {
				reason = "file is marked as too dark";
				return true;
			}
			if (!Settings.IncludeMissingFiles && !File.Exists(entry.Path)) {
				reason = "file does not exist";
				return true;
			}
			if (!FileUtils.IsPathFFmpegSafe(entry.Path)) {
				entry.Flags.Set(EntryFlags.MetadataError);
				reason = "path contains characters not encodable to UTF-8 (e.g. lone surrogate from a mangled emoji) — FFmpeg cannot open it";
				return true;
			}

			if (Settings.FilterByFileSize && (entry.FileSize.BytesToMegaBytes() > Settings.MaximumFileSize ||
				entry.FileSize.BytesToMegaBytes() < Settings.MinimumFileSize)) {
				reason = "file size is outside the configured range";
				return true;
			}
			if (Settings.FilterByFilePathContains) {
				bool contains = false;
				foreach (var f in Settings.FilePathContainsTexts) {
					if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(f, entry.Path)) {
						contains = true;
						break;
					}
				}
				if (!contains) {
					reason = "file path does not match the required patterns";
					return true;
				}
			}

			if (Settings.IgnoreReparsePoints) {
				// The flag is stamped at FileEntry creation; entries from databases written
				// before it existed get a one-time stat here and carry the result forward.
				if (!entry.Flags.Has(EntryFlags.ReparsePointChecked)) {
					try {
						FileAttributes attributes = File.GetAttributes(entry.Path);
						entry.Flags.Set(EntryFlags.ReparsePoint, (attributes & FileAttributes.ReparsePoint) != 0);
						entry.Flags.Set(EntryFlags.ReparsePointChecked);
					}
					catch { } // missing/inaccessible file — the existence check above already covers it
				}
				if (entry.Flags.Has(EntryFlags.ReparsePoint)) {
					reason = "file is a reparse point";
					return true;
				}
			}
			if (Settings.FilterByFilePathNotContains) {
				bool contains = false;
				foreach (var f in Settings.FilePathNotContainsTexts) {
					if (System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(f, entry.Path)) {
						contains = true;
						break;
					}
				}
				if (contains) {
					reason = "file path matches an excluded pattern";
					return true;
				}
			}

			return false;
		}

		/// <summary>
		/// Whether an earlier scan marked this file as too dark to be compared. Older versions took black
		/// bars for a part of the picture and so marked videos with large bars as well. That mark is taken
		/// back here, by the frames they stored. For images they stored none.
		/// </summary>
		bool IsTooDark(FileEntry entry) {
			if (!entry.Flags.Has(EntryFlags.TooDark))
				return false;
			if (entry.mediaInfo == null || entry.grayBytes == null)
				return true;
			byte[][] frames = positionList.Select(p => entry.grayBytes.GetValueOrDefault(GetGrayBytesIndex(entry, p)))
				.Where(gray => gray?.Length == GrayBytesUtils.GrayByteValueLength).ToArray()!;
			if (frames.Length == 0 || BlackBars.AreTooDark(frames))
				return true;
			entry.Flags.Set(EntryFlags.TooDark, false);
			return false;
		}

		bool InvalidEntryForDuplicateCheck(FileEntry entry) =>
			entry.invalid || entry.mediaInfo == null || entry.Flags.Has(EntryFlags.ThumbnailError) || (!entry.IsImage && entry.grayBytes.Count < Settings.ThumbnailCount);

		public static Task<bool> LoadDatabase() => Task.Run(DatabaseUtils.LoadDatabase);
		/// <summary>
		/// Loads the database from a custom folder. Callers with a configured custom
		/// database folder must use this at startup — the parameterless overload resolves
		/// the DEFAULT folder, and the custom one only took effect at the first scan
		/// (PrepareSearch), so every pre-scan consumer (backup restore's tombstone checks,
		/// database viewer, entry counts) read the wrong database.
		/// </summary>
		public static Task<bool> LoadDatabase(string? customDatabaseFolder) => Task.Run(() => {
			DatabaseUtils.CustomDatabaseFolder = string.IsNullOrEmpty(customDatabaseFolder) ? null : customDatabaseFolder;
			DatabaseUtils.InvalidateDatabaseFolder();
			return DatabaseUtils.LoadDatabase();
		});
		public static void SaveDatabase() => DatabaseUtils.SaveDatabase();
		public static void RemoveFromDatabase(FileEntry dbEntry) => DatabaseUtils.Database.Remove(dbEntry);

		// A DB entry can outlive its file. We tell an intentional deletion from a temporarily
		// offline drive by the place the file was in: drive connected but file gone = the user deleted it
		// (a "tombstone" whose fingerprint is kept when RememberDeletedContent is on, so a
		// re-download is recognized); drive or network share absent = merely offline, must NOT
		// count as deleted. See DriveCheck.
		public static bool IsDriveReady(string path) => new DriveCheck().IsConnected(path);
		public static bool PathIsTombstone(string path) => !File.Exists(path) && IsDriveReady(path);
		public static bool PathIsOffline(string path) => !File.Exists(path) && !IsDriveReady(path);

		public static void UpdateFilePathInDatabase(string newPath, FileEntry dbEntry) => DatabaseUtils.UpdateFilePath(newPath, dbEntry);
#pragma warning disable CS8601 // Possible null reference assignment
		public static bool GetFromDatabase(string path, out FileEntry? dbEntry) {
			if (!File.Exists(path)) {
				dbEntry = null;
				return false;
			}
			return DatabaseUtils.Database.TryGetValue(new FileEntry(path), out dbEntry);
		}
#pragma warning restore CS8601 // Possible null reference assignment
		public static void BlackListFileEntry(string filePath) => DatabaseUtils.BlacklistFileEntry(filePath);

		// Returns true if folderPath is covered by blacklistEntry.
		// Supports wildcard patterns (*, ?) in blacklistEntry — see https://github.com/0x90d/videoduplicatefinder/issues/582
		static bool IsBlackListed(string folderPath, string blacklistEntry) {
			bool hasWildcard = blacklistEntry.IndexOfAny(['*', '?']) >= 0;
			if (!hasWildcard) {
				if (!folderPath.StartsWith(blacklistEntry, StringComparison.OrdinalIgnoreCase))
					return false;
				if (folderPath.Length == blacklistEntry.Length)
					return true;
				//Reason: https://github.com/0x90d/videoduplicatefinder/issues/249
				string relativePath = Path.GetRelativePath(blacklistEntry, folderPath);
				return !relativePath.StartsWith('.') && !Path.IsPathRooted(relativePath);
			}
			// Wildcard pattern without path separators: match against each individual segment of folderPath
			bool hasSeparator = blacklistEntry.Contains(Path.DirectorySeparatorChar) ||
								blacklistEntry.Contains(Path.AltDirectorySeparatorChar);
			if (!hasSeparator) {
				string[] segments = folderPath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
					StringSplitOptions.RemoveEmptyEntries);
				return segments.Any(s => System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(blacklistEntry, s));
			}
			// Wildcard pattern with path separators: match against the full path
			return System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(blacklistEntry, folderPath);
		}

		// True if the entry's folder is covered by the current include list (honours IncludeSubDirectories).
		// Shared by the scan scope filters and the OsHash backfill so out-of-scope drives are never read.
		bool IsInIncludeScope(FileEntry entry) {
			if (!Settings.IncludeSubDirectories)
				return Settings.IncludeList.Contains(entry.Folder);
			return Settings.IncludeList.Any(f => {
				if (!entry.Folder.StartsWith(f))
					return false;
				if (entry.Folder.Length == f.Length)
					return true;
				//Reason: https://github.com/0x90d/videoduplicatefinder/issues/249
				string relativePath = Path.GetRelativePath(f, entry.Folder);
				return !relativePath.StartsWith('.') && !Path.IsPathRooted(relativePath);
			});
		}

		async Task GatherInfos() {
			try {
				// per-file analysis reports its own sub-stages
				InitProgress(DatabaseUtils.Database.Count, "");
				VideoSamplingMode samplingMode = Settings.FastAnalysisDecode ? VideoSamplingMode.FastDecodeV3 : VideoSamplingMode.FullDecodeV3;
				// Only in-scope entries count toward a drive's done/total — out-of-scope ones
				// are skipped in microseconds and would otherwise dilute the drive bars.
				bool CountsTowardDriveProgress(FileEntry entry) =>
					Settings.ScanAgainstEntireDatabase || IsInIncludeScope(entry);
				void CompleteEntry(FileEntry entry, DriveProgressTracker.Counter driveCounter) {
					if (CountsTowardDriveProgress(entry))
						driveCounter.Complete(entry.FileSize);
					IncrementProgress(entry.Path);
				}
				ValueTask ProcessEntry(FileEntry entry, DriveProgressTracker.Counter driveCounter, CancellationToken token) {
					if (!pauseTokenSource.TryWaitWhilePaused(token))
						return ValueTask.CompletedTask; // canceled while paused — the loop token ends the iteration

					try {
						bool resampleVideo = !entry.IsImage && entry.SamplingMode != samplingMode;
						entry.invalid = InvalidEntry(entry, out bool reportProgress, out string? invalidReason, resampleVideo);
						if (entry.invalid && invalidReason != null)
							LogExcludedFile(entry, invalidReason);

						bool wasInvalid = entry.invalid;
						bool skipEntry = false;
						string? skipReason = null;
						skipEntry |= entry.invalid;
						if (!skipEntry && SkipsFailedSampling(entry, Settings.AlwaysRetryFailedSampling)) {
							skipEntry = true;
							skipReason = "previous thumbnail sampling failed and retry is disabled";
						}

						if (!skipEntry && !Settings.ScanAgainstEntireDatabase && !IsInIncludeScope(entry)) {
							skipEntry = true;
							skipReason = "path is not in the included directories list";
						}

						if (skipEntry) {
							entry.invalid = true;
							if (!wasInvalid && skipReason != null)
								LogExcludedFile(entry, skipReason);
							if (reportProgress)
								CompleteEntry(entry, driveCounter);
							return ValueTask.CompletedTask;
						}

						// Cache a cheap content fingerprint so a future scan can detect this file was
						// MOVED (same OsHash, old path gone) and relink it without re-decoding. Runs once
						// per entry — computed here for new files and backfilled for pre-OsHash entries,
						// then persisted. Best-effort: a missing/locked file leaves it null.
						// Only fingerprint files inside the include list, so "scan against entire database"
						// (which compares every historical entry) never spins up out-of-scope drives for a read.
						if (entry.OsHash == null && IsInIncludeScope(entry))
							entry.OsHash = OsHashUtils.TryCompute(entry.Path);

						// Videos probed before exact lengths were kept are probed once more. Like the
						// fingerprint above, that alone is no reason to read files outside the include list.
						bool lacksExactLength = !entry.IsImage && entry.mediaInfo is { ExactDuration: null } &&
							(resampleVideo || IsInIncludeScope(entry));

						if (Settings.AlwaysRetryFailedSampling)
							ForgetUnreadablePositions(entry);

						if (Settings.IncludeMissingFiles && entry.grayBytes?.Count > 0 &&
							(!resampleVideo || !File.Exists(entry.Path))) {
							bool hasAllInformation = entry.IsImage && HasUsableCachedGray(entry, 0);
							if (!entry.IsImage) {
								hasAllInformation = true;
								int readable = 0;
								for (int i = 0; i < positionList.Count; i++) {
									double position = GetGrayBytesIndex(entry, positionList[i]);
									if (HasUsableCachedGray(entry, position)) {
										if (entry.grayBytes[position] != null)
											readable++;
										continue;
									}
									hasAllInformation = false;
									break;
								}
								if (readable < FileEntry.RequiredFrames(positionList.Count))
									hasAllInformation = false; // left to the sampler below, which says so
							}
							// A gray-complete entry may still need embedding backfill — but only
							// when the file is actually readable; tombstones (deleted files kept
							// for comparison) stay fully-cached and the AI pass abstains for them.
							if (hasAllInformation && aiEmbeddingPipeline != null && File.Exists(entry.Path)) {
								if (entry.IsImage) {
									hasAllInformation = !aiEmbeddingPipeline.WantsEmbedding(entry, 0);
								}
								else {
									for (int i = 0; i < positionList.Count && hasAllInformation; i++)
										hasAllInformation = !aiEmbeddingPipeline.WantsEmbedding(entry, GetGrayBytesIndex(entry, positionList[i]));
								}
							}
							// The same goes for the exact length and the samples that depend on it.
							if (hasAllInformation && !entry.IsImage &&
								(lacksExactLength || FfmpegEngine.NeedsNextSecondSamples(entry, positionList, Settings.MaxSamplingDurationSeconds)) &&
								File.Exists(entry.Path))
								hasAllInformation = false;
							if (hasAllInformation) {
								ClearSamplingErrors(entry, decoded: false);
								// Thumbnails are cached but audio fingerprint might still be needed
								if (!deferAudioFingerprints && NeedsAudioFingerprint(entry, Settings.EnablePartialClipDetection, Settings.AlwaysRetryFailedSampling)) {
									string cachedAudioPath = entry.Path;
									string audioStageLabel = T("Scan.Stage.AudioFingerprint");
									ReportProgress(cachedAudioPath, audioStageLabel);
									ScanCrashJournal.Begin(ScanCrashJournal.PhaseAudio, cachedAudioPath);
									try {
										ExtractAudioFingerprint(entry, cancelationTokenSource.Token,
											onProgress: p => ReportProgress(cachedAudioPath, audioStageLabel, (int)(p * 100), 100));
									}
									finally {
										ScanCrashJournal.End();
									}
								}
								CompleteEntry(entry, driveCounter);
								return ValueTask.CompletedTask;
							}
						}

						// Tombstone/offline safety: the file is gone (deleted, or its drive is
						// unmounted). A fully-cached entry was already kept above; one with
						// incomplete cached data cannot be (re)analysed without the file, so
						// exclude it from this scan instead of spawning ffprobe/ffmpeg on a
						// missing path (which only errors).
						if (!File.Exists(entry.Path)) {
							entry.invalid = true;
							CompleteEntry(entry, driveCounter);
							return ValueTask.CompletedTask;
						}

						if (resampleVideo)
							entry.ResetVideoSamples(samplingMode);

						// This is for people upgrading from an older VDF version
						// Or if you create a new database, start and immediately stop the scan and then try to scan again
						entry.grayBytes ??= new Dictionary<double, byte[]?>();
						entry.PHashes ??= new Dictionary<double, ulong?>();

						// Before the samplers consult their "already sampled" gates: discard
						// legacy-sized cached frames so those positions get re-extracted (#881).
						HealLegacyGrayBytes(entry);

						// Native binding: the probe opens the decoder the sampling below needs anyway
						// and reads the media info from it, instead of an ffprobe process that opens
						// and analyses the file a second time. Ownership passes to the sampler.
						// Isolated native decoding: a decode worker probes and samples in one go.
						FFTools.FFmpegNative.VideoStreamDecoder? probeDecoder = null;
						FFTools.DecodeWorker.WorkerSampleResult? prefetchedSamples = null;
						if (!entry.IsImage && (entry.mediaInfo == null || lacksExactLength)) {
							ReportProgress(entry.Path, T("Scan.Stage.Probing"));
							MediaInfo? info = null;
							if (FfmpegEngine.DecodeWorkers != null) {
								prefetchedSamples = FfmpegEngine.ProbeAndSampleInWorker(entry, positionList, Settings.MaxSamplingDurationSeconds,
									aiEmbeddingPipeline, Settings.ExtendedFFToolsLogging, out bool workerCrashed, token);
								if (workerCrashed && entry.mediaInfo == null) {
									// Like a crash-journal quarantine (#861): skipped from now on unless
									// "Always retry failed sampling".
									Logger.Instance.Warn($"'{entry.Path}' crashed the native decoder; the file is excluded from this and future scans (unless 'Always retry failed sampling' is enabled).");
									entry.invalid = true;
									entry.MarkSamplingFailed();
									CompleteEntry(entry, driveCounter);
									return ValueTask.CompletedTask;
								}
								info = prefetchedSamples?.MediaInfo;
							}
							else if (FfmpegEngine.UseNativeBinding) {
								// In-process decode: crash breadcrumbs like the sampling itself (#861).
								ScanCrashJournal.Begin(ScanCrashJournal.PhaseSampling, entry.Path);
								try {
									probeDecoder = FfmpegEngine.OpenNativeForProbe(entry.Path, Settings.ExtendedFFToolsLogging, out info);
								}
								finally {
									ScanCrashJournal.End();
								}
							}
							bool probeTimedOut = false;
							if (info == null)
								info = FFProbeEngine.GetMediaInfo(entry.Path, Settings.ExtendedFFToolsLogging, out probeTimedOut, token);
							// A video that was probed before stays usable when probing it again fails or
							// crashes a worker.
							info ??= entry.mediaInfo;
							if (info == null) {
								entry.invalid = true;
								// The next scan probes it again either way.
								if (!probeTimedOut)
									entry.Flags.Set(EntryFlags.MetadataError);
								CompleteEntry(entry, driveCounter);
								return ValueTask.CompletedTask;
							}

							entry.mediaInfo = info;
						}

						// Crash breadcrumbs (#861) only around work that actually decodes: each
						// Begin/End is a file write, and a warm rescan used to pay two per cached
						// entry for samplers that returned without opening the file.
						bool decodes;
						if (entry.IsImage) {
							decodes = entry.grayBytes.Count == 0 || aiEmbeddingPipeline?.WantsEmbedding(entry, 0) == true;
							if (decodes)
								ScanCrashJournal.Begin(ScanCrashJournal.PhaseImage, entry.Path);
							try {
								if (entry.grayBytes.Count == 0) {
									if (!GetGrayBytesFromImage(entry, Settings.UseExifCreationDate, Settings.ExtendedFFToolsLogging, aiEmbeddingPipeline, token))
										entry.invalid = true;
								}
								else {
									// Gray bytes cached from an earlier scan — backfill just the embedding.
									TryQueueImageEmbeddingFrame(entry, aiEmbeddingPipeline, Settings.ExtendedFFToolsLogging, token);
								}
							}
							finally {
								if (decodes)
									ScanCrashJournal.End();
							}
						}
						else {
							string entryPath = entry.Path;
							int totalSamples = positionList.Count;
							string samplingLabel = T("Scan.Stage.SamplingFrames");
							decodes = FfmpegEngine.NeedsVideoSampling(entry, positionList, Settings.MaxSamplingDurationSeconds, aiEmbeddingPipeline);
							if (decodes)
								ScanCrashJournal.Begin(ScanCrashJournal.PhaseSampling, entryPath);
							try {
								if (!FfmpegEngine.GetGrayBytesFromVideo(entry, positionList, Settings.MaxSamplingDurationSeconds,
										Settings.ExtendedFFToolsLogging,
										onSampleComplete: (done) => ReportProgress(entryPath, samplingLabel, done, totalSamples),
										embeddingSink: aiEmbeddingPipeline, openDecoder: probeDecoder, prefetched: prefetchedSamples, cancelToken: token))
									entry.invalid = true;
							}
							finally {
								if (decodes)
									ScanCrashJournal.End();
							}
						}
						if (!entry.invalid)
							ClearSamplingErrors(entry, decodes);

						// Audio fingerprint — videos only, only when enabled,
						// skipped if already cached or flagged as having no audio track,
						// and left to the compare when it follows (deferAudioFingerprints).
						if (!deferAudioFingerprints && NeedsAudioFingerprint(entry, Settings.EnablePartialClipDetection, Settings.AlwaysRetryFailedSampling)) {
							string audioPath = entry.Path;
							string audioLabel = T("Scan.Stage.AudioFingerprint");
							ReportProgress(audioPath, audioLabel);
							ScanCrashJournal.Begin(ScanCrashJournal.PhaseAudio, audioPath);
							try {
								ExtractAudioFingerprint(entry, cancelationTokenSource.Token,
									onProgress: p => ReportProgress(audioPath, audioLabel, (int)(p * 100), 100));
							}
							finally {
								ScanCrashJournal.End();
							}
						}

						CompleteEntry(entry, driveCounter);
						return ValueTask.CompletedTask;
					}
					catch (OperationCanceledException) {
						throw;
					}
					catch (Exception ex) {
						// One bad file must not tear down a multi-hour scan. Flag the entry
						// so it's skipped on subsequent runs (unless AlwaysRetryFailedSampling)
						// and log enough detail to identify the culprit.
						Logger.Instance.Error($"Unhandled error processing '{entry.Path}': {ex}");
						entry.invalid = true;
						entry.MarkSamplingFailed();
						CompleteEntry(entry, driveCounter);
						return ValueTask.CompletedTask;
					}
				}

				// Per-drive concurrency: one spinning disk collapses to a fraction of its
				// sequential throughput when many files are read at once (seek thrash), while
				// an SSD wants high queue depth — a single global parallelism cannot fit a
				// mixed SSD+HDD scan. Each drive therefore runs its own loop at a parallelism
				// matched to its storage, all drives concurrently, so a fast drive is never
				// held back by a slow one. Probe candidates are restricted to files this scan
				// may read anyway — classification must not spin up out-of-scope drives.
				List<DriveScanGroup> driveGroups = DriveScanPlanner.PartitionByDrive(DatabaseUtils.Database);
				if (Settings.MaxDegreeOfParallelism == 1) {
					// Documented promise: 1 = strictly one file at a time. Drives run
					// sequentially, no probing needed (speed class stays unknown).
					driveProgressTracker = new DriveProgressTracker(driveGroups, CountsTowardDriveProgress, classified: false);
					for (int i = 0; i < driveGroups.Count; i++) {
						DriveProgressTracker.Counter counter = driveProgressTracker.CounterFor(i);
						await Parallel.ForEachAsync(driveGroups[i].Entries, new ParallelOptions { CancellationToken = cancelationTokenSource.Token, MaxDegreeOfParallelism = 1 },
							(entry, token) => ProcessEntry(entry, counter, token));
					}
				}
				else {
					DriveScanPlanner.ClassifyGroups(driveGroups, Settings.DriveTypeOverrides,
						DriveScanPlanner.IsNetworkRoot,
						group => DriveScanPlanner.ProbeSeekLatencyMs(
							group.Entries.Where(CountsTowardDriveProgress)),
						DriveScanPlanner.QueryHasSeekPenalty);
					DriveScanPlanner.AssignParallelism(driveGroups, Settings.MaxDegreeOfParallelism, Settings.HddMaxDegreeOfParallelism, Environment.ProcessorCount);
					driveProgressTracker = new DriveProgressTracker(driveGroups, CountsTowardDriveProgress, classified: true);
					var driveTasks = new List<Task>(driveGroups.Count);
					for (int i = 0; i < driveGroups.Count; i++) {
						DriveScanGroup group = driveGroups[i];
						DriveProgressTracker.Counter counter = driveProgressTracker.CounterFor(i);
						Logger.Instance.Info($"Drive '{group.Root}': {group.Entries.Count:N0} file(s), concurrency {group.DegreeOfParallelism} ({(group.SpeedClass == DriveSpeedClass.Fast ? "fast" : "slow")}, {group.ClassSource})");
						driveTasks.Add(Parallel.ForEachAsync(group.Entries, new ParallelOptions { CancellationToken = cancelationTokenSource.Token, MaxDegreeOfParallelism = group.DegreeOfParallelism },
							(entry, token) => ProcessEntry(entry, counter, token)));
					}
					await Task.WhenAll(driveTasks);
				}
			}
			catch (OperationCanceledException) { }
			finally {
				driveProgressTracker = null;
				LogExcludedSummary();
				// One worker per parallel slot was useful while hashing; keep a couple for
				// the later phases (partial-clip verification, thumbnails).
				FfmpegEngine.DecodeWorkers?.TrimIdle(2);
			}
		}


	internal static void ExtractAudioFingerprint(FileEntry entry, CancellationToken ct = default, Action<double>? onProgress = null) {
		// The probe already lists the streams. Without an audio stream there is nothing to
		// decode, and the FFmpeg process path would report such a file as a failed extraction
		// (null), which "Always retry failed sampling" would then retry on every scan.
		if (entry.mediaInfo?.Streams is { Length: > 0 } streams &&
			!streams.Any(s => string.Equals(s.CodecType, "audio", StringComparison.OrdinalIgnoreCase))) {
			entry.Flags.Set(EntryFlags.AudioFingerprintError, false);
			entry.Flags.Set(EntryFlags.NoAudioTrack);
			entry.AudioFingerprint = Array.Empty<uint>();
			return;
		}
		uint[]? fp = FFTools.ChromaprintEngine.ExtractFingerprint(entry.Path, false, ct, onProgress);
		if (fp != null)
			entry.Flags.Set(EntryFlags.AudioFingerprintError, false); // a retry succeeded
		if (fp == null && ct.IsCancellationRequested) {
			// Stop/cancel mid-file is not a file error. Flagging here poisoned the entry
			// permanently: both the AudioFingerprintError flag and the non-null empty
			// fingerprint block every retry gate, so the file would never be fingerprinted
			// again. Leave the entry untouched and let the next scan retry it.
			return;
		}
		if (fp == null) {
			// null = extraction failed (error or no audio stream)
			entry.Flags.Set(EntryFlags.AudioFingerprintError);
			entry.AudioFingerprint = Array.Empty<uint>();
		}
		else if (fp.Length == 0) {
			// FFmpeg ran but produced no samples (file has no usable audio)
			entry.Flags.Set(EntryFlags.NoAudioTrack);
			entry.AudioFingerprint = Array.Empty<uint>();
		}
		else if (IsSilentFingerprint(fp)) {
			// Silent tracks produce all-zero fingerprints, which Hamming-match any
			// other silent track at 100% and cause false-positive partial-clip groups.
			entry.Flags.Set(EntryFlags.SilentAudioTrack);
			entry.AudioFingerprint = Array.Empty<uint>();
		}
		else {
			entry.AudioFingerprint = fp;
		}
	}

	/// <summary>
	/// Returns true when every block in the fingerprint is zero. For silent or
	/// near-silent audio the chroma bins collapse to equal values, and the 32
	/// comparison pairs in <see cref="Chromaprint.Pipeline.FingerprintCalculator"/>
	/// all resolve to the non-greater branch, producing uniformly zero blocks.
	/// </summary>
	internal static bool IsSilentFingerprint(uint[] fp) {
		if (fp.Length == 0) return false;
		for (int i = 0; i < fp.Length; i++)
			if (fp[i] != 0u) return false;
		return true;
	}

	// Mirrored compare snapshots for the group-membership checks and the comparison across full
		// seconds, built once per entry and compare run (see GetGroupingFlip), and released when
		// the compare ends.
		readonly ConcurrentDictionary<FileEntry, (byte[]?[] Gray, ulong?[]? PHashes)> groupingFlips =
			new(ReferenceEqualityComparer.Instance);

		/// <summary>
		/// The pair verdict the group-membership checks use: a duplicate in the normal orientation
		/// or, with "compare horizontally flipped" on, with <paramref name="a"/> mirrored, the same
		/// two orientations the pair search tries. Checking the normal orientation only kept a
		/// mirrored copy out of a group whose representative is the original, and the daisy-chain
		/// validation then split the original away from its mirrored copies.
		/// Copies that are damaged in different places can have too little in common to be compared.
		/// That does not speak against a group in which both of them match another file.
		/// </summary>
		internal bool IsDuplicateForGrouping(FileEntry a, FileEntry b) {
			if (CheckIfDuplicate(a, null, null, b, out _) || ShareTooFewFrames(a, b))
				return true;
			if (!Settings.CompareHorizontallyFlipped || a.compareGray == null)
				return false;
			var flipped = GetGroupingFlip(a);
			return CheckIfDuplicate(a, flipped.Gray, flipped.PHashes, b, out _);
		}

		static bool ShareTooFewFrames(FileEntry a, FileEntry b) {
			byte[]?[] grayA = a.compareGray!, grayB = b.compareGray!;
			int shared = 0;
			for (int j = 0; j < grayA.Length; j++)
				if (grayA[j] != null && grayB[j] != null)
					shared++;
			return shared < FileEntry.RequiredFrames(grayA.Length);
		}

		/// <summary>
		/// The one that can be read at more of the sampled moments, <paramref name="a"/> on a tie. It represents
		/// their group: a damaged file can match two different videos, for example by the same opening titles.
		/// </summary>
		static FileEntry MoreComplete(FileEntry a, FileEntry b) {
			static int ReadableFrames(FileEntry entry) => entry.compareGray!.Count(gray => gray != null);
			return ReadableFrames(b) > ReadableFrames(a) ? b : a;
		}

		(byte[]?[] Gray, ulong?[]? PHashes) GetGroupingFlip(FileEntry entry) => groupingFlips.GetOrAdd(entry, e => {
			byte[]?[] gray = CreateFlippedGrayBytes(e);
			return (gray, Settings.UsePHashing || Settings.CombineGrayscaleAndPHash ? ComputePHashesFromGray(gray) : null);
		});

		/// <summary>
		/// Whether two videos count as consecutive whole seconds and the shorter one was sampled for
		/// the length of the longer one too (<see cref="FileEntry.ForNextFullSecond"/>).
		/// <paramref name="shorter"/> then holds those samples, which show the same moments as the
		/// regular ones of <paramref name="longer"/>.
		/// </summary>
		internal static bool TryAlignAcrossFullSecond(FileEntry a, FileEntry b, out FileEntry shorter, out FileEntry longer) {
			if (a.compareNextSecond is { } nextA && nextA.mediaInfo!.Duration == b.mediaInfo!.Duration) {
				(shorter, longer) = (nextA, b);
				return true;
			}
			if (b.compareNextSecond is { } nextB && nextB.mediaInfo!.Duration == a.mediaInfo!.Duration) {
				(shorter, longer) = (nextB, a);
				return true;
			}
			(shorter, longer) = (a, b);
			return false;
		}

		/// <summary>
		/// The verdict on two videos on both sides of a full second, compared at the same moments
		/// (<see cref="TryAlignAcrossFullSecond"/>); false for any other pair. The classic checks
		/// only: embeddings exist for the regular samples alone.
		/// </summary>
		internal bool CheckAcrossFullSecond(FileEntry a, FileEntry b, out float difference, out DuplicateFlags flags) {
			difference = 1f;
			flags = DuplicateFlags.None;
			if (!TryAlignAcrossFullSecond(a, b, out FileEntry shorter, out FileEntry longer))
				return false;
			bool isDuplicate = CheckIfDuplicateClassic(shorter, null, null, longer, out difference, out flags);
			if (Settings.CompareHorizontallyFlipped) {
				var flipped = GetGroupingFlip(shorter);
				if (CheckIfDuplicateClassic(shorter, flipped.Gray, flipped.PHashes, longer, out float flippedDifference, out DuplicateFlags algorithms) &&
					(!isDuplicate || flippedDifference < difference)) {
					isDuplicate = true;
					difference = flippedDifference;
					flags = DuplicateFlags.Flipped | algorithms;
				}
			}
			return isDuplicate;
		}

		/// <summary>
		/// The length check for two videos on both sides of a full second. The regular comparison
		/// measures in whole seconds, where 3.98 s and 4.02 s are a third apart and past the default
		/// tolerance; here the exact difference counts as well.
		/// </summary>
		internal static bool LengthsMatchAcrossFullSecond(MediaInfo a, MediaInfo b, Settings settings) {
			bool Match(TimeSpan lengthA, TimeSpan lengthB) =>
				Math.Abs(lengthA.TotalSeconds - lengthB.TotalSeconds) <=
				Math.Min(settings.GetDurationToleranceSeconds(lengthA.TotalSeconds), settings.GetDurationToleranceSeconds(lengthB.TotalSeconds));
			return Match(a.Duration, b.Duration) || Match(a.ExactDuration ?? a.Duration, b.ExactDuration ?? b.Duration);
		}

		/// <summary>
		/// Second pass of <see cref="ScanForDuplicates"/>: compares every video that ends just before
		/// a full second with those that count as that length, at the same moments
		/// (<see cref="CheckAcrossFullSecond"/>). It runs when the groups of the regular comparison
		/// are final and only adds to them: a match joins the groups of both videos when at least
		/// half of the pairs between them match. Mixed into the regular comparison, these matches
		/// would pull a video out of one group into another and could leave its old partner alone.
		/// For a video that is in no group yet, only the pairs sampled at the same moments count:
		/// the others can differ even between copies, and would keep it out of the results.
		/// </summary>
		void AddPairsAcrossFullSecond(List<FileEntry> videos) {
			List<FileEntry> candidates = videos.Where(e => e.compareNextSecond != null).ToList();
			if (candidates.Count == 0)
				return;
			ILookup<TimeSpan, FileEntry> videosByLength = videos.ToLookup(e => e.mediaInfo!.Duration);
			Dictionary<string, DuplicateItem> items = Duplicates.ToDictionary(d => d.Path);
			var groups = new Dictionary<FileEntry, List<FileEntry>>(ReferenceEqualityComparer.Instance);
			foreach (var group in videos.Where(e => items.ContainsKey(e.Path)).GroupBy(e => items[e.Path].GroupId)) {
				List<FileEntry> members = group.ToList();
				foreach (FileEntry member in members)
					groups[member] = members;
			}

			InitProgress(candidates.Count, T("Scan.Stage.ComparingDuplicates"));
			var matches = new ConcurrentBag<(FileEntry Shorter, FileEntry Longer, float Difference, DuplicateFlags Flags)>();
			try {
				Parallel.ForEach(candidates, new ParallelOptions { CancellationToken = cancelationTokenSource.Token, MaxDegreeOfParallelism = MatchingParallelDegree }, shorter => {
					if (!pauseTokenSource.TryWaitWhilePaused(cancelationTokenSource.Token))
						return; // canceled while paused — the parallel loop's token ends the iteration
					groups.TryGetValue(shorter, out List<FileEntry>? group);
					// The best match in each group will do. Thousands of similar clips, as cameras
					// record them, would otherwise add up to millions of matches.
					var best = new Dictionary<object, (FileEntry Shorter, FileEntry Longer, float Difference, DuplicateFlags Flags)>(ReferenceEqualityComparer.Instance);
					foreach (FileEntry longer in videosByLength[shorter.compareNextSecond!.mediaInfo!.Duration]) {
						List<FileEntry>? otherGroup = groups.GetValueOrDefault(longer);
						if ((group == null || group != otherGroup) &&
							shorter.SamplingMode == longer.SamplingMode &&
							LengthsMatchAcrossFullSecond(shorter.mediaInfo!, longer.mediaInfo!, Settings) &&
							PassesFolderMatchGate(shorter, longer) &&
							CheckAcrossFullSecond(shorter, longer, out float difference, out DuplicateFlags flags) &&
							(!best.TryGetValue(otherGroup ?? (object)longer, out var match) || difference < match.Difference))
							best[otherGroup ?? (object)longer] = (shorter, longer, difference, flags);
					}
					foreach (var match in best.Values)
						matches.Add(match);
					IncrementProgress(shorter.Path);
				});
			}
			catch (OperationCanceledException) {
				return; // the caller sees the canceled token and aborts
			}

			// Best matches first; the paths settle ties, so that the same files give the same groups.
			int countBefore = Duplicates.Count, groupsJoined = 0;
			var rejected = new HashSet<(List<FileEntry>, List<FileEntry>)>();
			foreach (var (shorter, longer, difference, flags) in matches
				.OrderBy(m => m.Difference)
				.ThenBy(m => m.Shorter.Path, StringComparer.Ordinal)
				.ThenBy(m => m.Longer.Path, StringComparer.Ordinal)) {
				List<FileEntry> group = groups.GetValueOrDefault(shorter) ?? [shorter];
				List<FileEntry> otherGroup = groups.GetValueOrDefault(longer) ?? [longer];
				if (group == otherGroup || rejected.Contains((group, otherGroup)))
					continue;
				if (!BelongTogether(group, otherGroup)) {
					rejected.Add((group, otherGroup));
					continue;
				}

				if (group.Count > 1 && otherGroup.Count > 1)
					groupsJoined++;
				bool shorterIsNew = !items.ContainsKey(shorter.Path), longerIsNew = !items.ContainsKey(longer.Path);
				Guid groupId = !shorterIsNew ? items[shorter.Path].GroupId : !longerIsNew ? items[longer.Path].GroupId : Guid.NewGuid();
				if (shorterIsNew)
					Add(shorter, longerIsNew ? DuplicateFlags.None : flags);
				if (longerIsNew)
					Add(longer, flags);
				group.AddRange(otherGroup);
				foreach (FileEntry member in group) {
					items[member.Path].GroupId = groupId;
					groups[member] = group;
				}

				void Add(FileEntry entry, DuplicateFlags itemFlags) {
					var item = new DuplicateItem(entry, difference, groupId, itemFlags);
					items.Add(entry.Path, item);
					Duplicates.Add(item);
				}
			}

			if (matches.Count > 0)
				Logger.Instance.Info($"Videos on both sides of a full second: added {Duplicates.Count - countBefore} file(s) to the results, joined {groupsJoined} pair(s) of groups");

			// Of groups with hundreds of files, some are enough to tell.
			bool BelongTogether(List<FileEntry> group, List<FileEntry> otherGroup) {
				bool addsOneVideo = group.Count == 1 || otherGroup.Count == 1;
				int pairs = 0, matching = 0;
				foreach (FileEntry a in group.Take(50)) {
					foreach (FileEntry b in otherGroup.Take(50)) {
						if (CheckAcrossFullSecond(a, b, out _, out _) || IsDuplicateForGrouping(a, b))
							matching++;
						else if (addsOneVideo && GetGrayBytesIndex(a, 1f) != GetGrayBytesIndex(b, 1f) && !TryAlignAcrossFullSecond(a, b, out _, out _))
							continue;
						pairs++;
					}
				}
				return matching * 2 >= pairs;
			}
		}

	static byte[]?[] CreateFlippedGrayBytes(FileEntry entry) {
			byte[]?[] source = entry.compareGray!;
			var flipped = new byte[]?[source.Length];
			for (int j = 0; j < source.Length; j++)
				// FlipGrayScale derives the side length from the array, so it handles both
				// current 32x32 data and 16x16 data from legacy (DbVersion < 2) databases.
				flipped[j] = source[j] is { } gray ? GrayBytesUtils.FlipGrayScale(gray) : null;
			return flipped;
		}

		// For the flip path this runs once per entry before its pair loop — never per
		// pair, the DCT is far too expensive for the per-pair hot path. Unreadable frames
		// have no hash. Null when any other frame cannot be hashed (legacy 16x16 data):
		// pHash checks using the result are skipped for that entry.
		internal static ulong?[]? ComputePHashesFromGray(byte[]?[] grayBytes) {
			var phashes = new ulong?[grayBytes.Length];
			for (int j = 0; j < grayBytes.Length; j++) {
				byte[]? gray = grayBytes[j];
				if (gray == null)
					continue;
				if (gray.Length != GrayBytesUtils.Side * GrayBytesUtils.Side)
					return null;
				phashes[j] = pHash.PerceptualHash.ComputePHashFromGray32x32(gray);
			}
			return phashes;
		}

		/// <summary>Returns true if the last <paramref name="depth"/> path segments of both folder paths are equal (case-insensitive).</summary>
	static bool SameFolderAtDepth(ReadOnlySpan<char> a, ReadOnlySpan<char> b, int depth) {
		for (int i = 0; i < depth; i++) {
			while (a.Length > 0 && (a[^1] == Path.DirectorySeparatorChar || a[^1] == Path.AltDirectorySeparatorChar))
				a = a[..^1];
			while (b.Length > 0 && (b[^1] == Path.DirectorySeparatorChar || b[^1] == Path.AltDirectorySeparatorChar))
				b = b[..^1];

			int sepA = a.LastIndexOf(Path.DirectorySeparatorChar);
			if (Path.DirectorySeparatorChar != Path.AltDirectorySeparatorChar) {
				int alt = a.LastIndexOf(Path.AltDirectorySeparatorChar);
				if (alt > sepA) sepA = alt;
			}
			int sepB = b.LastIndexOf(Path.DirectorySeparatorChar);
			if (Path.DirectorySeparatorChar != Path.AltDirectorySeparatorChar) {
				int alt = b.LastIndexOf(Path.AltDirectorySeparatorChar);
				if (alt > sepB) sepB = alt;
			}

			var segA = sepA >= 0 ? a[(sepA + 1)..] : a;
			var segB = sepB >= 0 ? b[(sepB + 1)..] : b;

			if (!segA.Equals(segB, StringComparison.OrdinalIgnoreCase))
				return false;

			a = sepA >= 0 ? a[..sepA] : ReadOnlySpan<char>.Empty;
			b = sepB >= 0 ? b[..sepB] : ReadOnlySpan<char>.Empty;
		}
		return true;
	}

		/// <summary>
		/// Whether a pair of files is allowed to match under the configured folder match
		/// mode. Every comparison pass must apply this - the partial clip passes (audio
		/// and AI) used to skip it and grouped same-folder clips under DifferentFolderOnly (#870).
		/// </summary>
		internal bool PassesFolderMatchGate(FileEntry a, FileEntry b) =>
			Settings.FolderMatchMode switch {
				FolderMatchMode.SameFolderOnly => SameFolderAtDepth(a.Folder, b.Folder, Settings.SameFolderDepth),
				FolderMatchMode.DifferentFolderOnly => !SameFolderAtDepth(a.Folder, b.Folder, Settings.SameFolderDepth),
				_ => true,
			};

	void LogMissingPHash(string path) {
			if (missingPHashFiles.TryAdd(path, 0))
				Logger.Instance.Warn($"Missing pHash data for '{path}' — file will be skipped in pHash comparisons. Re-scan to repopulate.");
		}

	/// <summary>
		/// Builds the transient compare snapshot for <paramref name="entry"/>: gray-byte
		/// arrays aligned with <see cref="positionList"/> order and, when pHashing is
		/// enabled, the pHash of every sampled position (computed once and cached back
		/// into <see cref="FileEntry.PHashes"/> where missing — this prefill is what
		/// keeps the parallel per-pair hot path free of dictionary writes). Returns
		/// false when the stored data is incomplete for the current scan settings —
		/// those entries are excluded from the comparison instead of failing on every
		/// pair.
		/// </summary>
		/// <summary>
		/// A cached gray frame is usable when it exists and, if it holds data, that data has
		/// the current pipeline's 32x32 size. A stored null means "sampled and failed" and
		/// stays usable here — the retry policy elsewhere owns that decision. Only wrong-sized
		/// frames (legacy 16x16 data migrated from an old database, #881) disqualify the cache.
		/// </summary>
		internal static bool HasUsableCachedGray(FileEntry entry, double idx) =>
			entry.grayBytes.TryGetValue(idx, out byte[]? cached) &&
			(cached == null || cached.Length == GrayBytesUtils.Side * GrayBytesUtils.Side);

		/// <summary>
		/// #881: databases migrated from the 16x16 era carry 256-byte gray frames verbatim,
		/// and every "already sampled" gate keys on position presence — so they were reused
		/// forever, and with pHash disabled nothing checked their size until
		/// <see cref="GrayBytesUtils.PercentageDifference"/> read past the end of the shorter
		/// buffer and aborted the scan. Removing them (with their stale pHashes) makes the
		/// affected positions resample like missing ones, healing the database in place.
		/// </summary>
		internal static void HealLegacyGrayBytes(FileEntry entry) {
			if (!(entry.grayBytes?.Count > 0)) return;
			List<double>? stale = null;
			foreach (var frame in entry.grayBytes)
				if (frame.Value != null && frame.Value.Length != GrayBytesUtils.Side * GrayBytesUtils.Side)
					(stale ??= new()).Add(frame.Key);
			if (stale == null) return;
			foreach (double key in stale) {
				entry.grayBytes.Remove(key);
				entry.PHashes?.Remove(key);
			}
			Logger.Instance.Info($"Resampling '{entry.Path}': {stale.Count} cached frame(s) had a legacy size and were discarded.");
		}

		internal bool TryBuildCompareSnapshot(FileEntry entry, bool usePHashing) {
			if (entry.IsImage) {
				if (!entry.grayBytes.TryGetValue(0, out byte[]? imageGray) || imageGray == null
					|| imageGray.Length != GrayBytesUtils.Side * GrayBytesUtils.Side)
					return false;
				entry.compareGray = new[] { imageGray };
				if (Settings.UseAiMatching)
					BuildAiCompareSnapshot(entry, new[] { (double)0 }, entry.compareGray);
				return true;
			}

			if (!TryBuildVideoSnapshot(entry, positionList, usePHashing))
				return false;
			entry.compareNextSecond = entry.ForNextFullSecond(Settings.MaxSamplingDurationSeconds) is { } next &&
				TryBuildVideoSnapshot(next, positionList, usePHashing) ? next : null;
			// AI snapshot last, after every validation that can still drop the entry —
			// a dropped entry must leave no dangling snapshot behind (the end-of-phase
			// cleanup only visits the validated ScanList). Missing embeddings never drop
			// an entry — the classic modes still work and the AI pass abstains for null slots.
			if (Settings.UseAiMatching)
				BuildAiCompareSnapshot(entry, positionList.Select(p => GetGrayBytesIndex(entry, p)).ToArray(), entry.compareGray!);
			return true;
		}

		/// <summary>
		/// The gray frames and pHashes of <see cref="TryBuildCompareSnapshot"/> for a video, null at the
		/// positions that cannot be read; false when that leaves too few (<see cref="FileEntry.RequiredFrames"/>).
		/// </summary>
		bool TryBuildVideoSnapshot(FileEntry entry, List<float> positions, bool usePHashing) {
			var gray = new byte[]?[positions.Count];
			int readable = 0;
			for (int j = 0; j < positions.Count; j++) {
				double idx = GetGrayBytesIndex(entry, positions[j]);
				if (!entry.grayBytes.TryGetValue(idx, out byte[]? data))
					return false;
				if (data == null)
					continue;
				// Legacy 16x16 data from a migrated database: comparing it against a modern
				// 32x32 frame crashed the whole scan inside PercentageDifference (#881).
				// GatherInfos heals these by resampling; anything still wrong-sized here
				// (e.g. a missing file that cannot be resampled) is excluded instead.
				if (data.Length != GrayBytesUtils.Side * GrayBytesUtils.Side)
					return false;
				gray[j] = data;
				readable++;
			}
			if (readable < FileEntry.RequiredFrames(positions.Count))
				return false;

			if (usePHashing) {
				var phashes = new ulong?[positions.Count];
				for (int j = 0; j < positions.Count; j++) {
					if (gray[j] == null)
						continue;
					double idx = GetGrayBytesIndex(entry, positions[j]);
					if (entry.PHashes.TryGetValue(idx, out ulong? cached) && cached.HasValue) {
						phashes[j] = cached.Value;
						continue;
					}
					phashes[j] = pHash.PerceptualHash.ComputePHashFromGray32x32(gray[j]!);
					entry.PHashes[idx] = phashes[j]; // cache for future quick rescans; also heals stored nulls
				}
				entry.comparePHashes = phashes;
			}
			entry.compareGray = gray;
			return true;
		}

		/// <summary>
		/// AI-pass snapshot: the entry's quantized embeddings aligned with the compare
		/// order, plus the black-frame guard — an embedding only participates when its
		/// gray frame has enough non-dark pixels (dark frames embed near-identically
		/// regardless of content, which would turn the union pass into a false-positive
		/// generator on fade-outs and night scenes).
		/// </summary>
		void BuildAiCompareSnapshot(FileEntry entry, double[] positionKeys, byte[]?[] gray) {
			AI.UnionEmbeddingStore? store = unionEmbeddingStore;
			var embeddings = new byte[]?[positionKeys.Length];
			var valid = new bool[positionKeys.Length];
			for (int j = 0; j < positionKeys.Length; j++) {
				embeddings[j] = store?.GetEmbedding(entry, positionKeys[j]);
				valid[j] = gray[j] != null && GrayBytesUtils.VerifyGrayScaleValues(gray[j]!);
			}
			entry.compareEmbeddings = embeddings;
			entry.compareEmbeddingValid = valid;
		}

		/// <summary>
		/// Mean embedding similarity over the positions where both entries have a valid
		/// (non-dark, successfully embedded) vector; -1 when fewer than half of the
		/// compared positions qualify — the AI pass then abstains for this pair rather
		/// than letting one coincidental bright frame decide a mostly-dark file.
		/// </summary>
		internal static float ComputeAiSimilarity(FileEntry entry, FileEntry compItem) {
			byte[]?[]? ea = entry.compareEmbeddings;
			byte[]?[]? eb = compItem.compareEmbeddings;
			if (ea == null || eb == null)
				return -1f;
			bool[]? va = entry.compareEmbeddingValid;
			bool[]? vb = compItem.compareEmbeddingValid;
			int n = Math.Min(ea.Length, eb.Length);
			float sum = 0f;
			int count = 0;
			for (int j = 0; j < n; j++) {
				byte[]? x = ea[j];
				byte[]? y = eb[j];
				if (x == null || y == null)
					continue;
				if (va != null && j < va.Length && !va[j])
					continue;
				if (vb != null && j < vb.Length && !vb[j])
					continue;
				sum += AI.EmbeddingMath.CosineSimilarity(x, y);
				count++;
			}
			return count < FileEntry.RequiredFrames(n) ? -1f : sum / count;
		}

		internal bool CheckIfDuplicate(FileEntry entry, byte[]?[]? overrideGray, ulong?[]? overridePHashes, FileEntry compItem, out float difference) =>
			CheckIfDuplicate(entry, overrideGray, overridePHashes, compItem, out difference, out _, out _);

		internal bool CheckIfDuplicate(FileEntry entry, byte[]?[]? overrideGray, ulong?[]? overridePHashes, FileEntry compItem, out float difference, out bool aiMatched) =>
			CheckIfDuplicate(entry, overrideGray, overridePHashes, compItem, out difference, out aiMatched, out _);

		/// <summary>
		/// The pair verdict: the classic gray-bytes/pHash check, unioned with the AI
		/// embedding pass when <see cref="Settings.UseAiMatching"/> is on — a pair the
		/// classic mode rejects still counts as a duplicate when the mean embedding
		/// similarity reaches <see cref="Settings.AiPercent"/> (<paramref name="aiMatched"/>
		/// reports that case so callers can flag it). The AI pass only runs on the
		/// normal orientation: embeddings are measured flip-robust, so re-running it
		/// for the flipped comparison would only duplicate work.
		/// <paramref name="algorithms"/> reports which classic algorithm(s) matched;
		/// it is only populated by the combined grayscale+pHash mode (#842).
		/// </summary>
		internal bool CheckIfDuplicate(FileEntry entry, byte[]?[]? overrideGray, ulong?[]? overridePHashes, FileEntry compItem, out float difference, out bool aiMatched, out DuplicateFlags algorithms) {
			aiMatched = false;
			if (CheckIfDuplicateClassic(entry, overrideGray, overridePHashes, compItem, out difference, out algorithms))
				return true;
			if (overrideGray != null || !Settings.UseAiMatching)
				return false;
			float aiSimilarity = ComputeAiSimilarity(entry, compItem);
			if (aiSimilarity < Settings.AiPercent / 100f)
				return false;
			difference = 1f - aiSimilarity;
			aiMatched = true;
			return true;
		}

		/// <summary>
		/// Compares two files by their frames and, when that is no match and their black bars differ, by the
		/// pictures inside the bars.
		/// </summary>
		bool CheckIfDuplicateClassic(FileEntry entry, byte[]?[]? overrideGray, ulong?[]? overridePHashes, FileEntry compItem, out float difference, out DuplicateFlags algorithms) {
			byte[]?[] gray = overrideGray ?? entry.compareGray!, compGray = compItem.compareGray!;
			ulong?[]? pHashes = overrideGray != null ? overridePHashes : entry.comparePHashes, compPHashes = compItem.comparePHashes;
			bool match = CompareFrames(gray, pHashes, compGray, compPHashes, entry.IsImage, 0, out difference, out algorithms);
			if (!entry.compareHasBars && !compItem.compareHasBars)
				return match;

			// Bars that both files have make frames more alike. Leaving them out never turns a mismatch into a match.
			var bars = new BarsOfPair(entry.comparePicture!, flipped: overrideGray != null, compItem.comparePicture!);
			if (match && bars.ComparesFrames) {
				int uncounted = bars.GetUncounted(Settings.IgnoreBlackPixels);
				if (uncounted == 0 || CompareFrames(gray, pHashes, compGray, compPHashes, entry.IsImage, uncounted, out difference, out algorithms))
					return true;
			}
			difference = 1f;
			algorithms = DuplicateFlags.None;
			if (!bars.ComparesPictures)
				return false;
			(gray, compGray) = BlackBars.CutOff(gray, bars.AreaA, compGray, bars.AreaB);
			if (!entry.IsImage && (Settings.UsePHashing || Settings.CombineGrayscaleAndPHash))
				(pHashes, compPHashes) = (ComputePHashesFromGray(gray), ComputePHashesFromGray(compGray));
			return CompareFrames(gray, pHashes, compGray, compPHashes, entry.IsImage, 0, out difference, out algorithms);
		}

		bool CompareFrames(byte[]?[] gray, ulong?[]? pHashes, byte[]?[] compGray, ulong?[]? compPHashes, bool isImage, int uncounted, out float difference, out DuplicateFlags algorithms) {
			bool ignoreBlackPixels = Settings.IgnoreBlackPixels;
			bool ignoreWhitePixels = Settings.IgnoreWhitePixels;
			algorithms = DuplicateFlags.None;
			difference = 1f;

			if (isImage) {
				var image = new FrameDifference(uncounted);
				image.Add(gray[0]!, compGray[0]!, ignoreBlackPixels, ignoreWhitePixels);
				difference = image.Value;
				bool isImageDuplicate = difference <= 1.0f - Settings.Percent / 100f;
				// Images always compare by grayscale (single frame; the pHash quorum has
				// nothing to vote over) — in combined mode the badge says so honestly.
				if (isImageDuplicate && Settings.CombineGrayscaleAndPHash)
					algorithms = DuplicateFlags.GrayscaleMatched;
				return isImageDuplicate;
			}

			if (Settings.CombineGrayscaleAndPHash) {
				// #842 combined mode: both classic algorithms judge every pair. Either
				// match makes the pair a duplicate; the flags record which one(s) found
				// it, and when both did the better (smaller) difference is reported —
				// the same rule the flip-vs-normal selection uses.
				bool grayMatched = TryCompareGrayVideos(gray, compGray, uncounted, ignoreBlackPixels, ignoreWhitePixels, out float grayDifference);
				bool pHashMatched = TryComparePHashes(pHashes, compPHashes, out float pHashDifference);
				if (!grayMatched && !pHashMatched)
					return false;
				if (grayMatched)
					algorithms |= DuplicateFlags.GrayscaleMatched;
				if (pHashMatched)
					algorithms |= DuplicateFlags.PHashMatched;
				difference = grayMatched && pHashMatched ? Math.Min(grayDifference, pHashDifference)
					: grayMatched ? grayDifference : pHashDifference;
				return true;
			}

			if (Settings.UsePHashing)
				return TryComparePHashes(pHashes, compPHashes, out difference);

			return TryCompareGrayVideos(gray, compGray, uncounted, ignoreBlackPixels, ignoreWhitePixels, out difference);
		}

		bool TryComparePHashes(ulong?[]? phashes, ulong?[]? phashesComp, out float difference) {
			difference = 1f;
			float differenceLimitpHash = Settings.Percent / 100f;

			// Entries with unrecoverable pHash data were dropped during snapshot
			// building; a null array only occurs on the flip path when the flipped
			// hashes could not be computed.
			if (phashes == null || phashesComp == null)
				return false;

			// A pair is a duplicate when at least PHashRequiredMatchingSampleRatio
			// of the sampled positions individually pass the similarity threshold.
			// Comparing only one position made a single coincidental frame (black
			// intro, title card) enough to report two unrelated videos as
			// duplicates — and a single divergent frame enough to miss real ones.
			// Positions that one of the videos cannot be read at do not count.
			int positions = Math.Min(phashes.Length, phashesComp.Length);
			if (positions == 0)
				return false;
			int sampleCount = positions, requiredSamples = FileEntry.RequiredFrames(positions);
			int requiredMatches = GetRequiredSampleMatches(sampleCount);
			int matches = 0, compared = 0;
			// Mean dissimilarity over ALL sampled positions, not just the matching ones:
			// dividing both orientations by the same sampleCount keeps the normal and
			// flipped `difference` values comparable for the flip-vs-normal selection in
			// TryCheckDuplicate, and stops a fully divergent frame from being hidden
			// behind the high average of the few frames that happened to pass.
			float pHashDiffSum = 0f;

			for (int j = 0; j < positions; j++) {
				if (phashes[j] is not { } hash || phashesComp[j] is not { } hashComp) {
					if (--sampleCount < requiredSamples)
						return false;
					requiredMatches = GetRequiredSampleMatches(sampleCount);
					continue;
				}
				bool pass = pHash.PHashCompare.IsDuplicateByPercent(hash, hashComp, out float similarity, differenceLimitpHash, strict: true);
				pHashDiffSum += 1f - similarity;
				compared++;
				if (pass)
					matches++;
				else if (matches + (sampleCount - compared) < requiredMatches)
					return false; // quorum unreachable — skip the remaining samples
			}
			if (matches < requiredMatches)
				return false;

			difference = pHashDiffSum / sampleCount;
			return !float.IsNaN(difference);
		}

		/// <summary>
		/// How many of this many compared positions must match by pHash. The number for all positions is the
		/// same for every pair in a scan; the compare phase precomputes it (matchingRequiredSampleMatches).
		/// Direct/diagnostic callers leave it null and compute locally.
		/// </summary>
		int GetRequiredSampleMatches(int sampleCount) =>
			matchingRequiredSampleMatches is int precomputed && sampleCount == positionList.Count
				? precomputed
				: Math.Max(1, (int)Math.Ceiling(sampleCount * Math.Clamp(Settings.PHashRequiredMatchingSampleRatio, 0.01f, 1f)));

		bool TryCompareGrayVideos(byte[]?[] grayBytes, byte[]?[] compGray, int uncounted, bool ignoreBlackPixels, bool ignoreWhitePixels, out float difference) {
			difference = 1f;
			float differenceLimit = 1.0f - Settings.Percent / 100f;
			int allowedGaps = grayBytes.Length - FileEntry.RequiredFrames(grayBytes.Length);
			var video = new FrameDifference(uncounted);
			for (int j = 0; j < grayBytes.Length; j++) {
				if (grayBytes[j] is not { } frame || compGray[j] is not { } compFrame) {
					if (--allowedGaps < 0)
						return false;
					continue;
				}
				video.Add(frame, compFrame, ignoreBlackPixels, ignoreWhitePixels);
				if (video.LowestWith(framesLeft: grayBytes.Length - j - 1) > differenceLimit) // the remaining frames cannot make up for it
					return false;
			}
			float result = video.Value;
			if (!(result <= differenceLimit)) // also when there was nothing to compare (NaN)
				return false;
			difference = result;
			return true;
		}

		internal void ScanForDuplicates() {
			groupingFlips.Clear();
			Dictionary<string, DuplicateItem>? duplicateDict = new();
			// Maps GroupId -> representative FileEntry for that group.
			// Used to prevent merging groups whose representatives aren't similar.
			Dictionary<Guid, FileEntry> groupRepresentatives = new();
			// Maps GroupId -> its members, so merging two groups relabels only the
			// absorbed group's items instead of scanning every duplicate found so far
			// while holding the lock.
			Dictionary<Guid, List<DuplicateItem>> groupMembers = new();
			int mergesBlocked = 0;
			missingPHashFiles.Clear();

			//Exclude existing database entries which not met current scan settings
			List<FileEntry> ScanList = new();

			Logger.Instance.Info("Prepare list of items to compare...");
			foreach (FileEntry entry in DatabaseUtils.Database) {
				if (!InvalidEntryForDuplicateCheck(entry)) {
					ScanList.Add(entry);
				}
			}

			// Materialize per-entry compare snapshots so the per-pair hot path works on
			// plain arrays instead of probing Dictionary<double,...> with recomputed keys.
			// Entries whose stored data is incomplete for the current settings are dropped
			// here (previously they would have failed mid-comparison on every pair).
			// The combined mode (#842) needs the pHash snapshots (and flip hashes) too.
			bool usePHashing = Settings.UsePHashing || Settings.CombineGrayscaleAndPHash;
			int droppedSnapshots = 0;
			{
				if (Settings.UseAiMatching && unionEmbeddingStore == null) {
					// Compare-only run (no scan phase loaded the sidecar in this process).
					unionEmbeddingStore = AI.UnionEmbeddingStore.Load();
					if (unionEmbeddingStore.Count == 0)
						Logger.Instance.Info("AI matching: no cached embeddings found — the AI pass will abstain. Run a scan to compute them.");
				}
				List<FileEntry> validated = new(ScanList.Count);
				foreach (FileEntry entry in ScanList) {
					if (TryBuildCompareSnapshot(entry, usePHashing)) {
						// compareIndex preserves list ordering so symmetric comparisons can be skipped.
						entry.compareIndex = validated.Count;
						validated.Add(entry);
					}
					else
						droppedSnapshots++;
				}
				ScanList = validated;
				// Once per file and before comparing: all threads start with the same files, so each would do it again.
				Parallel.ForEach(ScanList, new ParallelOptions { MaxDegreeOfParallelism = MatchingParallelDegree }, entry => entry.FindBars());
				// The snapshots now hold references to every embedding this compare needs;
				// drop the store so the sidecar's memory is reclaimable after the phase.
				unionEmbeddingStore = null;
			}
			if (droppedSnapshots > 0)
				Logger.Instance.Warn($"Excluded {droppedSnapshots} file(s) with incomplete cached scan data (missing or wrong-sized gray bytes for the current thumbnail positions). Rescan to repopulate.");

			Logger.Instance.Info($"Scanning for duplicates in {ScanList.Count:N0} files");
			// The effective matching configuration, so "setting X seems to do nothing"
			// reports (#893) are answerable from the log alone. GUI profile cards may
			// have overwritten what the user believes they configured.
			string matchingAlgorithm = Settings.CombineGrayscaleAndPHash ? "grayscale+pHash" : Settings.UsePHashing ? "pHash" : "grayscale";
			Logger.Instance.Info($"Matching settings: algorithm={matchingAlgorithm}, threshold={Settings.Percent}%, ignore black pixels={(Settings.IgnoreBlackPixels ? "on" : "off")}, ignore white pixels={(Settings.IgnoreWhitePixels ? "on" : "off")}, flipped compare={(Settings.CompareHorizontallyFlipped ? "on" : "off")}, AI matching={(Settings.UseAiMatching ? "on" : "off")}");
			// Precompute the pHash quorum threshold once for the whole phase (see field note).
			matchingRequiredSampleMatches = null;
			if (usePHashing)
				matchingRequiredSampleMatches = GetRequiredSampleMatches(positionList.Count);
			int matchingParallelism = MatchingParallelDegree;
			Logger.Instance.Info($"Matching concurrency: {matchingParallelism} worker(s) on {Environment.ProcessorCount} logical processor(s) (configured: matching={Settings.MatchingMaxDegreeOfParallelism}, media reads={Settings.MaxDegreeOfParallelism})");

			InitProgress(ScanList.Count, T("Scan.Stage.ComparingDuplicates"));

			// Duration buckets are keyed by whole seconds to keep percent-based tolerance intact.
			const int bucketSizeSeconds = 1;
			var imageEntries = new List<FileEntry>();
			var videoEntries = new List<FileEntry>();
			var videoBuckets = new Dictionary<int, List<FileEntry>>();
			const int largeBucketThreshold = 400;

			for (int i = 0; i < ScanList.Count; i++) {
				var entry = ScanList[i];
				if (entry.IsImage) {
					imageEntries.Add(entry);
					continue;
				}
				videoEntries.Add(entry);
				// Bucket by duration seconds for candidate reduction in the large-data path.
				int bucketKey = (int)Math.Floor(entry.mediaInfo!.Duration.TotalSeconds / bucketSizeSeconds);
				if (!videoBuckets.TryGetValue(bucketKey, out var bucket)) {
					bucket = new List<FileEntry>();
					videoBuckets.Add(bucketKey, bucket);
				}
				bucket.Add(entry);
			}

			if (videoEntries.Any(e => e.SamplingMode == VideoSamplingMode.Unversioned))
				Logger.Instance.Warn("Unversioned cached video samples are compared only with each other. Rescan available files to refresh their samples.");
			else if (videoEntries.Select(e => e.SamplingMode).Distinct().Skip(1).Any())
				Logger.Instance.Info("Cached video samples from different decode modes are compared separately. Rescan available files to use one mode.");

			void MergeDuplicate(FileEntry entry, FileEntry compItem, float difference, DuplicateFlags flags) {
				lock (duplicateDict) {
					bool foundBase = duplicateDict.TryGetValue(entry.Path, out DuplicateItem? existingBase);
					bool foundComp = duplicateDict.TryGetValue(compItem.Path, out DuplicateItem? existingComp);

					if (foundBase && foundComp) {
						//this happens with 4+ identical items:
						//first, 2+ duplicate groups are found independently, they are merged in this branch
						if (existingBase!.GroupId != existingComp!.GroupId) {
							// Before merging two groups, verify that the representative
							// of each group is similar to the other group's representative.
							// This prevents daisy-chain merging where a single bridging
							// pair pulls two unrelated groups together.
							if (!IsDuplicateForGrouping(groupRepresentatives[existingBase.GroupId], groupRepresentatives[existingComp.GroupId])) {
								mergesBlocked++;
								return; // Representatives aren't similar — don't merge.
							}
							Guid groupID = existingComp!.GroupId;
							List<DuplicateItem> baseMembers = groupMembers[existingBase.GroupId];
							foreach (DuplicateItem dup in groupMembers[groupID]) {
								dup.GroupId = existingBase.GroupId;
								baseMembers.Add(dup);
							}
							groupMembers.Remove(groupID);
							// Keep one representative, that of the absorbing group unless the other is more complete.
							groupRepresentatives[existingBase.GroupId] = MoreComplete(groupRepresentatives[existingBase.GroupId], groupRepresentatives[groupID]);
							groupRepresentatives.Remove(groupID);
						}
					}
					else if (foundBase) {
						// New item joining an existing group — verify it matches the representative.
						FileEntry rep = groupRepresentatives[existingBase!.GroupId];
						if (!IsDuplicateForGrouping(rep, compItem)) {
							mergesBlocked++;
							return;
						}
						var newItem = new DuplicateItem(compItem, difference, existingBase.GroupId, flags);
						if (duplicateDict.TryAdd(compItem.Path, newItem))
							groupMembers[existingBase.GroupId].Add(newItem);
						groupRepresentatives[existingBase.GroupId] = MoreComplete(rep, compItem);
					}
					else if (foundComp) {
						// New item joining an existing group — verify it matches the representative.
						FileEntry rep = groupRepresentatives[existingComp!.GroupId];
						if (!IsDuplicateForGrouping(rep, entry)) {
							mergesBlocked++;
							return;
						}
						var newItem = new DuplicateItem(entry, difference, existingComp.GroupId, flags);
						if (duplicateDict.TryAdd(entry.Path, newItem))
							groupMembers[existingComp.GroupId].Add(newItem);
						groupRepresentatives[existingComp.GroupId] = MoreComplete(rep, entry);
					}
					else {
						var groupId = Guid.NewGuid();
						var compDup = new DuplicateItem(compItem, difference, groupId, flags);
						var entryDup = new DuplicateItem(entry, difference, groupId, DuplicateFlags.None);
						duplicateDict.TryAdd(compItem.Path, compDup);
						duplicateDict.TryAdd(entry.Path, entryDup);
						groupMembers[groupId] = new List<DuplicateItem> { compDup, entryDup };
						groupRepresentatives[groupId] = MoreComplete(entry, compItem);
					}
				}
			}

			bool TryCheckDuplicate(FileEntry entry, FileEntry compItem, byte[]?[]? flippedGrayBytes, ulong?[]? flippedPHashes, out float difference, out DuplicateFlags flags) {
				flags = DuplicateFlags.None;
				difference = 0;
				bool isDuplicate = CheckIfDuplicate(entry, null, null, compItem, out difference, out bool aiMatched, out DuplicateFlags algorithms);
				if (isDuplicate)
					flags |= algorithms;
				if (aiMatched)
					flags |= DuplicateFlags.AiMatched;
				if (Settings.CompareHorizontallyFlipped &&
					CheckIfDuplicate(entry, flippedGrayBytes, flippedPHashes, compItem, out float flippedDifference, out _, out DuplicateFlags flippedAlgorithms)) {
					if (!isDuplicate || flippedDifference < difference) {
						// The flipped pass is classic-only, so a better flipped match
						// supersedes an AI-only verdict (and its flag) with a classic one —
						// and carries its own orientation's algorithm flags (#842).
						flags = DuplicateFlags.Flipped | flippedAlgorithms;
						isDuplicate = true;
						difference = flippedDifference;
					}
				}
				return isDuplicate;
			}

			double GetDurationToleranceSeconds(double durationSeconds) =>
				Settings.GetDurationToleranceSeconds(durationSeconds);

			// Per-pair hot path. Roslyn emits this local function as a ~300-IL-byte method, above
			// the JIT's inline budget, so without the hint every compare loop pays a call with
			// spilled arguments per candidate pair (measurable in pHash-only mode).
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			void ComparePair(FileEntry entry, FileEntry compItem, byte[]?[]? flippedGrayBytes, ulong?[]? flippedPHashes, double entryDurationSeconds, double entryToleranceSeconds) {
				if (!entry.IsImage) {
					if (entry.SamplingMode != compItem.SamplingMode)
						return;
					double compDurationSeconds = compItem.mediaInfo!.Duration.TotalSeconds;
					double compToleranceSeconds = GetDurationToleranceSeconds(compDurationSeconds);
					double allowedSeconds = Math.Min(entryToleranceSeconds, compToleranceSeconds);
					double diffSeconds = Math.Abs(entryDurationSeconds - compDurationSeconds);
					if (diffSeconds > allowedSeconds)
						return;
				}

				if (!PassesFolderMatchGate(entry, compItem))
					return;

				bool isDuplicate = TryCheckDuplicate(entry, compItem, flippedGrayBytes, flippedPHashes, out float difference, out DuplicateFlags flags);

				// Hard links are the same data on disk, so a pair can only be one if the sizes match;
				// for videos the equal-duration test is a second cheap prefilter before the
				// AreSameFile syscalls. Images never carry a duration and are exempt from that
				// test. The diagnostic's copy of this gate in ScanEngine_Diagnostic.cs must agree.
				if (isDuplicate &&
					entry.FileSize == compItem.FileSize &&
					(entry.IsImage || entry.mediaInfo!.Duration == compItem.mediaInfo!.Duration) &&
					Settings.ExcludeHardLinks &&
					HardLinkUtils.AreSameFile(entry.Path, compItem.Path)) {
					isDuplicate = false;
				}

				if (isDuplicate)
					MergeDuplicate(entry, compItem, difference, flags);
			}

			// Compare one entry against candidate buckets (bucketed path).
			void CompareEntry(FileEntry entry, int entryIndex, IEnumerable<int> candidateBucketKeys) {
				if (!pauseTokenSource.TryWaitWhilePaused(cancelationTokenSource.Token))
					return; // canceled while paused — the parallel loop's token ends the iteration

				byte[]?[]? flippedGrayBytes = null;
				ulong?[]? flippedPHashes = null;
				double entryDurationSeconds = entry.mediaInfo!.Duration.TotalSeconds;
				double entryToleranceSeconds = GetDurationToleranceSeconds(entryDurationSeconds);

				if (Settings.CompareHorizontallyFlipped) {
					flippedGrayBytes = CreateFlippedGrayBytes(entry);
					if (usePHashing)
						flippedPHashes = ComputePHashesFromGray(flippedGrayBytes);
				}

				foreach (int bucketKey in candidateBucketKeys) {
					if (!videoBuckets.TryGetValue(bucketKey, out var bucketEntries))
						continue;
					foreach (var compItem in bucketEntries) {
						int compIndex = compItem.compareIndex;
						if (compIndex <= entryIndex)
							continue;

						ComparePair(entry, compItem, flippedGrayBytes, flippedPHashes, entryDurationSeconds, entryToleranceSeconds);
					}
				}
				IncrementProgress(entry.Path);
			}

			// Images are always compared linearly; bucketing is only applied to videos.
			void CompareImages() {
				Action<int> compareAction = i => {
					var entry = imageEntries[i];
					byte[]?[]? flippedGrayBytes = null;
					if (Settings.CompareHorizontallyFlipped)
						flippedGrayBytes = CreateFlippedGrayBytes(entry);
					for (int n = i + 1; n < imageEntries.Count; n++) {
						var compItem = imageEntries[n];

						// Images never take the pHash branch, so no flipped pHash is needed.
						ComparePair(entry, compItem, flippedGrayBytes, null, 0d, 0d);
					}
					IncrementProgress(entry.Path);
				};

				try {
					if (imageEntries.Count >= largeBucketThreshold) {
						Parallel.For(0, imageEntries.Count, new ParallelOptions { CancellationToken = cancelationTokenSource.Token, MaxDegreeOfParallelism = matchingParallelism }, compareAction);
					}
					else {
						for (int i = 0; i < imageEntries.Count; i++)
							compareAction(i);
					}
				}
				catch (OperationCanceledException) { }
			}

			// Linear compare path for small datasets to avoid bucket bookkeeping overhead.
			void CompareVideosLinear() {
				Action<int> compareAction = i => {
					if (!pauseTokenSource.TryWaitWhilePaused(cancelationTokenSource.Token))
						return; // canceled while paused — the loop guards below end the iteration

					var entry = videoEntries[i];
					byte[]?[]? flippedGrayBytes = null;
					ulong?[]? flippedPHashes = null;
					double entryDurationSeconds = entry.mediaInfo!.Duration.TotalSeconds;
					double entryToleranceSeconds = GetDurationToleranceSeconds(entryDurationSeconds);

					if (Settings.CompareHorizontallyFlipped) {
						flippedGrayBytes = CreateFlippedGrayBytes(entry);
						if (usePHashing)
							flippedPHashes = ComputePHashesFromGray(flippedGrayBytes);
					}

					for (int n = i + 1; n < videoEntries.Count; n++) {
						var compItem = videoEntries[n];

						ComparePair(entry, compItem, flippedGrayBytes, flippedPHashes, entryDurationSeconds, entryToleranceSeconds);
					}

					IncrementProgress(entry.Path);
				};

				try {
					if (videoEntries.Count >= largeBucketThreshold) {
						Parallel.For(0, videoEntries.Count, new ParallelOptions { CancellationToken = cancelationTokenSource.Token, MaxDegreeOfParallelism = matchingParallelism }, compareAction);
					}
					else {
						// compareAction returns early on cancellation instead of throwing,
						// so the sequential path must check the token itself.
						for (int i = 0; i < videoEntries.Count && !cancelationTokenSource.IsCancellationRequested; i++)
							compareAction(i);
					}
				}
				catch (OperationCanceledException) { }
			}

			try {
				CompareImages();

				if (videoEntries.Count < BucketActivationThreshold) {
					// Small dataset: keep the simpler linear path.
					CompareVideosLinear();
				}
				else {
					// Large dataset: use buckets to reduce candidate comparisons.
					var smallBuckets = videoBuckets.Where(kvp => kvp.Value.Count < largeBucketThreshold).ToList();
					var largeBuckets = videoBuckets.Where(kvp => kvp.Value.Count >= largeBucketThreshold).ToList();

					Parallel.ForEach(smallBuckets, new ParallelOptions { CancellationToken = cancelationTokenSource.Token, MaxDegreeOfParallelism = matchingParallelism }, bucket => {
						foreach (var entry in bucket.Value) {
							int entryIndex = entry.compareIndex;
							double durationSeconds = entry.mediaInfo!.Duration.TotalSeconds;
							double maxDiffSeconds = GetDurationToleranceSeconds(durationSeconds);
							double minDuration = Math.Max(0d, durationSeconds - maxDiffSeconds);
							double maxDuration = durationSeconds + maxDiffSeconds;
							int minKey = (int)Math.Floor(minDuration / bucketSizeSeconds);
							int maxKey = (int)Math.Floor(maxDuration / bucketSizeSeconds);
							CompareEntry(entry, entryIndex, Enumerable.Range(minKey, maxKey - minKey + 1));
						}
					});

					foreach (var bucket in largeBuckets) {
						Parallel.For(0, bucket.Value.Count, new ParallelOptions { CancellationToken = cancelationTokenSource.Token, MaxDegreeOfParallelism = matchingParallelism }, i => {
							var entry = bucket.Value[i];
							int entryIndex = entry.compareIndex;
							double durationSeconds = entry.mediaInfo!.Duration.TotalSeconds;
							double maxDiffSeconds = GetDurationToleranceSeconds(durationSeconds);
							double minDuration = Math.Max(0d, durationSeconds - maxDiffSeconds);
							double maxDuration = durationSeconds + maxDiffSeconds;
							int minKey = (int)Math.Floor(minDuration / bucketSizeSeconds);
							int maxKey = (int)Math.Floor(maxDuration / bucketSizeSeconds);
							CompareEntry(entry, entryIndex, Enumerable.Range(minKey, maxKey - minKey + 1));
						});
					}
				}
			}
			catch (OperationCanceledException) { }
			if (mergesBlocked > 0)
				Logger.Instance.Info($"Group merge validation: blocked {mergesBlocked} merge(s) where group representatives were not similar");
			if (missingPHashFiles.Count > 0)
				Logger.Instance.Warn($"pHash comparison: {missingPHashFiles.Count} file(s) had missing pHash data and were skipped in pHash comparisons. Delete the database (or rescan with 'Always retry failed sampling') to recompute.");
			Duplicates = new HashSet<DuplicateItem>(duplicateDict.Values);
			SplitDaisyChainGroups();
			AddPairsAcrossFullSecond(videoEntries);
			groupingFlips.Clear();

			// #842 combined mode: report what each algorithm contributed. The counts are
			// per flagged item (one item of each newly-found pair carries the flags).
			if (Settings.CombineGrayscaleAndPHash && Duplicates.Count > 0) {
				int grayOnly = 0, pHashOnly = 0, both = 0;
				foreach (DuplicateItem item in Duplicates) {
					bool g = item.Flags.HasFlag(DuplicateFlags.GrayscaleMatched);
					bool p = item.Flags.HasFlag(DuplicateFlags.PHashMatched);
					if (g && p) both++;
					else if (g) grayOnly++;
					else if (p) pHashOnly++;
				}
				Logger.Instance.Info($"Combined matching: {both} match(es) found by both algorithms, {grayOnly} only by grayscale, {pHashOnly} only by pHash");
			}

			// Release the transient snapshots; the gray-byte arrays themselves remain
			// owned by entry.grayBytes, only the alignment wrappers are dropped.
			foreach (FileEntry entry in ScanList) {
				entry.compareGray = null;
				entry.comparePHashes = null;
				entry.compareEmbeddings = null;
				entry.compareEmbeddingValid = null;
				entry.compareNextSecond = null;
			}
			matchingRequiredSampleMatches = null;
		}


		/// <summary>
		/// Phase 2 comparison: find pairs where a shorter video is a partial clip of a longer one,
		/// using audio fingerprint sliding-window matching.  Results are added to Duplicates.
		/// The comparison loop runs in parallel; grouping is applied sequentially afterward.
		/// </summary>
		internal AI.DenseEmbeddingStore? ScanForPartialDuplicates() {
			AI.DenseEmbeddingStore? coReadStore = null;
			if (deferredAudioPending) {
				deferredAudioPending = false;
				coReadStore = FingerprintPartialCandidates();
				if (cancelationTokenSource.IsCancellationRequested)
					return null;
			}
			Logger.Instance.Info("Partial clip detection: building fingerprint index...");

			// Collect eligible videos: not an image, has a usable fingerprint, not already grouped.
			// Exclude silent/all-zero fingerprints: they Hamming-match any other silent track
			// at 100% and produce meaningless partial-clip groups. Older scan databases written
			// before this check may still contain all-zero fingerprints, so filter at read time.
			var (videos, existingGroups) = SelectPartialCandidates(DatabaseUtils.Database
				.Where(e => !e.invalid && !e.IsImage && HasUsableAudioFingerprint(e)), includeAllGroupMembers: true);

			if (videos.Count < 2) {
				Logger.Instance.Info("Partial clip detection: fewer than 2 eligible videos, skipping.");
				return coReadStore;
			}

			Logger.Instance.Info($"Partial clip detection: comparing {videos.Count} video(s) (fingerprint blocks: min={videos.Min(e => e.AudioFingerprint!.Length)}, max={videos.Max(e => e.AudioFingerprint!.Length)})...");

			float simThreshold = (float)Settings.PartialClipSimilarityThreshold;
			InitProgress(videos.Count - 1, T("Scan.Stage.PartialCompare"));

			// Pairs that are not convincing yet may only be cut between two fingerprint blocks (#935).
			var nearMisses = new ConcurrentBag<(int sourceIdx, int clipIdx)>();
			float nearMissThreshold = Math.Min(simThreshold, PartialClipNearMissSimilarity);

			(var matches, long pairsChecked) = CollectPartialMatchCandidates(videos,
				pairPrefilter: (i, j) => {
					if (existingGroups.ContainsKey(j))
						return false; // grouped videos are sources only
					if ((videos[j].mediaInfo?.Duration ?? TimeSpan.Zero).TotalSeconds < 1.0)
						return false;
					// Fingerprint block sanity (each block ≈ 1 second)
					return videos[j].AudioFingerprint!.Length < videos[i].AudioFingerprint!.Length;
				},
				tryMatchPair: (i, j) => {
					var match = AudioClipMatch.Find(videos[j].AudioFingerprint!, videos[i].AudioFingerprint!, nearMissThreshold);
					if (match.IsConvincing(simThreshold))
						return (match.Similarity, match.OffsetSec);
					if (match.IsWorthASecondLook(simThreshold))
						nearMisses.Add((i, j));
					return null;
				});

			foreach (var match in RecheckNearMisses(videos, nearMisses, simThreshold))
				matches.Add(match);

			// --- Sequential phase: build groups from matches (preserving longest-source-first order) ---
			// A clip is kept with its first (longest) matching source. Sources whose only
			// candidate clips are already claimed are skipped entirely - adding them would
			// produce singleton groups in the result list.
			// Optional visual gate: drop pairs that match audio but differ visually at the
			// matched offset (e.g. videos sharing a backing track but otherwise unrelated).
			// Uses pHash when Settings.UsePHashing is on, else 32x32 grayscale percentage diff.
			var assignments = Settings.PartialClipRequireVisualMatch
				? AssignAndVerifyPartialClips(videos, matches,
					(source, clip, offsetSec) => {
						bool pass = VerifyPartialClipVisually(source, clip, offsetSec, out float visualSim);
						return (pass, visualSim);
					})
				: AssignPartialClipGroups(matches);

			EmitPartialClipAssignments(videos, assignments, existingGroups, DuplicateFlags.PartialClip,
				(source, clip, sim, offsetSec) => Logger.Instance.Info(
					$"[Partial] {Path.GetFileName(clip.Path)} in {Path.GetFileName(source.Path)}: sim={sim:P1} @ {offsetSec:0.###}s (threshold {Settings.PartialClipSimilarityThreshold:P0}, fp {clip.AudioFingerprint!.Length}/{source.AudioFingerprint!.Length} blocks)"));

			Logger.Instance.Info($"Partial clip detection: checked {pairsChecked} pair(s), found {matches.Count} candidate match(es), formed {assignments.Count} clip-source assignment(s).");
			return coReadStore;
		}

		/// <summary>
		/// Lowest audio similarity worth a second, sub-second look. An excerpt cut between two
		/// one-second fingerprint blocks scores 70-80% instead of 90% and more, while unrelated audio
		/// scores 55% on average (#935). Short, steady or mostly silent audio gets this far by chance;
		/// <see cref="AudioClipMatch"/> tells that apart.
		/// </summary>
		internal const float PartialClipNearMissSimilarity = 0.7f;

		/// <summary>Reads a clip's audio again for the near-miss check; replaceable so tests run without FFmpeg.</summary>
		internal Func<FileEntry, CancellationToken, uint[][]?> extractShiftedFingerprints = static (entry, ct) =>
			File.Exists(entry.Path) ? ChromaprintEngine.ExtractShiftedFingerprints(entry.Path, false, ct) : null;

		/// <summary>
		/// Second chance for pairs that scored just below the threshold or not clearly better than chance:
		/// reads each clip once more and compares it at sub-second offsets against the source fingerprints
		/// already in the database (#935).
		/// Storing finer fingerprints for every file would cost several times the memory and a full audio
		/// pass over the library, for the few pairs that need them. Changes nothing on the entries: a clip
		/// that cannot be read now keeps the fingerprint it has.
		/// </summary>
		List<(int sourceIdx, int clipIdx, float sim, double offsetSec)> RecheckNearMisses(
			List<FileEntry> videos, IReadOnlyCollection<(int sourceIdx, int clipIdx)> nearMisses, float simThreshold) {
			var found = new ConcurrentBag<(int sourceIdx, int clipIdx, float sim, double offsetSec)>();
			// AudioFingerprintError next to a usable fingerprint: this very read took the process down
			// before (crash journal), so it must not be repeated.
			var clips = nearMisses.Where(m => !videos[m.clipIdx].Flags.Has(EntryFlags.AudioFingerprintError))
				.GroupBy(m => m.clipIdx, m => m.sourceIdx).OrderBy(g => g.Key).ToList();
			if (clips.Count == 0 || cancelationTokenSource.IsCancellationRequested)
				return new();

			Logger.Instance.Info($"Partial clip detection: {nearMisses.Count} pair(s) similar but not convincing, reading the audio of {clips.Count} clip(s) again to compare them at sub-second offsets...");
			InitProgress(clips.Count, T("Scan.Stage.PartialNearMiss"));
			// Reads whole files, so each drive gets the same limit as for the fingerprints themselves.
			RunPerDrive(clips.ConvertAll(sources => videos[sources.Key]), "Near-miss clips", i => {
				if (!pauseTokenSource.TryWaitWhilePaused(cancelationTokenSource.Token))
					return; // canceled while paused — the loop's token ends the remaining iterations

				IGrouping<int, int> sources = clips[i];
				FileEntry clip = videos[sources.Key];
				uint[][]? shifted;
				ScanCrashJournal.Begin(ScanCrashJournal.PhaseAudio, clip.Path);
				try {
					shifted = extractShiftedFingerprints(clip, cancelationTokenSource.Token);
				}
				finally {
					ScanCrashJournal.End();
				}
				if (shifted != null) {
					foreach (int sourceIdx in sources) {
						var match = CompareShiftedFingerprints(shifted, videos[sourceIdx].AudioFingerprint!, simThreshold);
						if (match.IsConvincing(simThreshold))
							found.Add((sourceIdx, sources.Key, match.Similarity, match.OffsetSec));
					}
				}
				IncrementProgress(Path.GetFileName(clip.Path));
			});
			Logger.Instance.Info($"Partial clip detection: {found.Count} of these pair(s) match at a sub-second offset.");
			return found.ToList();
		}

		/// <summary>
		/// Best match of a clip's shifted fingerprints (<see cref="ChromaprintEngine.ExtractShiftedFingerprints"/>)
		/// in a source. The offset is where the clip's own start lies in the source, never negative.
		/// </summary>
		internal static AudioClipMatch CompareShiftedFingerprints(uint[][] shifted, uint[] source, float minSim = 0f) {
			AudioClipMatch best = default;
			for (int k = 0; k < shifted.Length; k++) {
				if (shifted[k].Length < 2) continue;
				var match = AudioClipMatch.Find(shifted[k], source, Math.Max(best.Similarity, minSim));
				if (match.Similarity > best.Similarity)
					best = match with { OffsetSec = Math.Max(0, match.OffsetSec - (k + 1) / (double)ChromaprintEngine.SubSecondSteps) };
			}
			return best;
		}

		/// <summary>
		/// The candidate list of a partial pass, sorted by duration descending, plus the index of
		/// every candidate an earlier pass already grouped, mapped to that group.
		/// Grouped videos stay out as clips, but keep serving as sources: skipping them entirely
		/// made a clip disappear as soon as a full copy of its source was added. A clip found
		/// that way joins the existing group. Audio must consider every member because a
		/// visual match can have a different soundtrack. When a folder rule is active,
		/// either pass needs all members because the folder gate runs per pair.
		/// </summary>
		(List<FileEntry> Videos, Dictionary<int, Guid> ExistingGroups) SelectPartialCandidates(IEnumerable<FileEntry> usable, bool includeAllGroupMembers = false) {
			StringComparer pathComparer = CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
			var groupOf = new Dictionary<string, Guid>(pathComparer);
			foreach (DuplicateItem d in Duplicates)
				groupOf.TryAdd(d.Path, d.GroupId);

			var candidates = new List<FileEntry>();
			var membersByGroup = new Dictionary<Guid, List<FileEntry>>();
			foreach (FileEntry e in usable) {
				if (!groupOf.TryGetValue(e.Path, out Guid group))
					candidates.Add(e);
				else if (membersByGroup.TryGetValue(group, out var members))
					members.Add(e);
				else
					membersByGroup[group] = new List<FileEntry> { e };
			}

			bool everyMember = includeAllGroupMembers || Settings.FolderMatchMode != FolderMatchMode.None;
			var sourceGroup = new Dictionary<FileEntry, Guid>(ReferenceEqualityComparer.Instance);
			foreach (var (group, members) in membersByGroup) {
				var ordered = members
					.OrderByDescending(e => e.mediaInfo?.Duration ?? TimeSpan.Zero)
					.ThenBy(e => e.Path, StringComparer.Ordinal);
				foreach (FileEntry member in everyMember ? ordered : ordered.Take(1)) {
					candidates.Add(member);
					sourceGroup[member] = group;
				}
			}

			var videos = candidates.OrderByDescending(e => e.mediaInfo?.Duration ?? TimeSpan.Zero).ToList();
			var existingGroups = new Dictionary<int, Guid>();
			for (int i = 0; i < videos.Count; i++)
				if (sourceGroup.TryGetValue(videos[i], out Guid group))
					existingGroups[i] = group;
			return (videos, existingGroups);
		}

		/// <summary>
		/// The candidate pair loop both partial passes (audio fingerprint and visual/AI)
		/// share: an upper-triangular parallel sweep over duration-descending videos with
		/// the common duration prefilters — the clip must be shorter than 95% of the
		/// source (near-full-length pairs belong to the visual duplicate scan) and at
		/// least <see cref="Settings.PartialClipMinRatio"/> of it. The list is sorted by
		/// duration descending, so the ratio only shrinks as j grows: once below the
		/// minimum nothing further in the row can qualify.
		/// Progress counts a source as done only once its whole row of pairs has been
		/// checked (counting at the loop head reported work that had not happened yet).
		/// <paramref name="pairPrefilter"/> runs before a pair counts as checked;
		/// <paramref name="tryMatchPair"/> returns similarity+offset for a match, null otherwise.
		/// </summary>
		(ConcurrentBag<(int sourceIdx, int clipIdx, float sim, double offsetSec)> Matches, long PairsChecked)
			CollectPartialMatchCandidates(
				List<FileEntry> videos,
				Func<int, int, bool>? pairPrefilter,
				Func<int, int, (float sim, double offsetSec)?> tryMatchPair) {
			var matches = new ConcurrentBag<(int sourceIdx, int clipIdx, float sim, double offsetSec)>();
			long pairsChecked = 0; // long: 162k videos are ~13 billion pairs - an int wrapped negative in the summary log (#865)
			try {
				Parallel.For(0, videos.Count - 1,
					new ParallelOptions {
						CancellationToken = cancelationTokenSource.Token,
						MaxDegreeOfParallelism = MatchingParallelDegree
					},
					i => {
						if (!pauseTokenSource.TryWaitWhilePaused(cancelationTokenSource.Token))
							return; // canceled while paused — the loop's token ends the remaining iterations

						double sourceSec = (videos[i].mediaInfo?.Duration ?? TimeSpan.Zero).TotalSeconds;
						if (sourceSec >= 1.0) {
							for (int j = i + 1; j < videos.Count; j++) {
								if (cancelationTokenSource.IsCancellationRequested) break;
								double clipSec = (videos[j].mediaInfo?.Duration ?? TimeSpan.Zero).TotalSeconds;
								double ratio = clipSec / sourceSec;
								if (ratio >= 0.95) continue;
								if (ratio < Settings.PartialClipMinRatio) break;
								// Centrally, so the audio AND the AI partial pass honor it (#870).
								if (!PassesFolderMatchGate(videos[i], videos[j])) continue;
								if (pairPrefilter != null && !pairPrefilter(i, j)) continue;
								Interlocked.Increment(ref pairsChecked);
								if (tryMatchPair(i, j) is { } match)
									matches.Add((i, j, match.sim, match.offsetSec));
							}
						}
						IncrementProgress(Path.GetFileName(videos[i].Path));
					});
			}
			catch (OperationCanceledException) { }
			return (matches, pairsChecked);
		}

		/// <summary>
		/// Adds the verified clip→source assignments to <see cref="Duplicates"/>: one
		/// shared group per source (added once, difference 0) plus each clip flagged
		/// with <paramref name="clipFlags"/> and its matched offset. A source an earlier pass
		/// already grouped (<paramref name="existingGroups"/>) is not added again; its clips
		/// join that group.
		/// </summary>
		void EmitPartialClipAssignments(
			List<FileEntry> videos,
			List<(int sourceIdx, int clipIdx, float sim, double offsetSec, Guid groupId)> assignments,
			IReadOnlyDictionary<int, Guid> existingGroups,
			DuplicateFlags clipFlags,
			Action<FileEntry, FileEntry, float, double> logMatch) {
			var addedSources = new HashSet<int>();
			foreach (var (si, ci, sim, offsetSec, assignedGroupId) in assignments) {
				FileEntry source = videos[si];
				FileEntry clip = videos[ci];

				if (Settings.ExtendedFFToolsLogging)
					logMatch(source, clip, sim, offsetSec);

				Guid groupId = assignedGroupId;
				if (existingGroups.TryGetValue(si, out Guid existingGroup))
					groupId = existingGroup;
				else if (addedSources.Add(si))
					Duplicates.Add(new DuplicateItem(source, 0f, groupId, DuplicateFlags.None));

				Duplicates.Add(new DuplicateItem(clip, 1f - sim, groupId, clipFlags) {
					PartialClipOffset = TimeSpan.FromSeconds(offsetSec)
				});
			}
		}

		/// <summary>
		/// Assigns every clip to a source and confirms the pair visually, giving a clip whose
		/// pair the gate drops to its next candidate source. Assigning first and verifying
		/// afterwards (the old order) lost the clip altogether when its first (longest) source
		/// failed the visual check, even with a correct source further down its candidate list;
		/// lowering the audio threshold made that more likely, since more wrong long sources
		/// come first (#925). Verifying every candidate up front would decode frames for all of
		/// them (17k candidates in that report, 5 survived), so this only verifies what the
		/// assignment actually picks and repeats with the rejected pairs removed until every
		/// assigned pair has passed. Each round rejects at least one pair, so it ends.
		/// </summary>
		internal List<(int sourceIdx, int clipIdx, float sim, double offsetSec, Guid groupId)> AssignAndVerifyPartialClips(
			List<FileEntry> videos,
			IEnumerable<(int sourceIdx, int clipIdx, float sim, double offsetSec)> matches,
			Func<FileEntry, FileEntry, double, (bool pass, float visualSim)> verify) {
			var candidates = matches.ToList();
			var passed = new HashSet<(int, int)>();
			var rejected = new HashSet<(int, int)>();
			for (int round = 1; ; round++) {
				var assignments = AssignPartialClipGroups(candidates.Where(m => !rejected.Contains((m.sourceIdx, m.clipIdx))));
				var unverified = assignments.Where(a => !passed.Contains((a.sourceIdx, a.clipIdx))).ToList();
				if (unverified.Count == 0)
					return assignments;
				if (round > 1)
					Logger.Instance.Info($"Partial clip detection: {unverified.Count} clip(s) reassigned to their next candidate source, verifying again (round {round})");

				var kept = RunPartialClipVisualGate(videos, unverified, verify);
				if (cancelationTokenSource.IsCancellationRequested) {
					foreach (var a in kept)
						passed.Add((a.sourceIdx, a.clipIdx));
					return assignments.Where(a => passed.Contains((a.sourceIdx, a.clipIdx))).ToList();
				}
				var keptPairs = kept.Select(a => (a.sourceIdx, a.clipIdx)).ToHashSet();
				foreach (var a in unverified) {
					if (keptPairs.Contains((a.sourceIdx, a.clipIdx)))
						passed.Add((a.sourceIdx, a.clipIdx));
					else
						rejected.Add((a.sourceIdx, a.clipIdx));
				}
			}
		}

		/// <summary>
		/// Runs <paramref name="verify"/> over every candidate assignment and returns the ones that
		/// pass, ordered deterministically. Its own progress phase: the gate decodes frames off disk
		/// and can outlast the audio pass that produced the assignments, so leaving it silent left
		/// the UI showing that pass's completed counters for minutes on end (#831).
		/// <paramref name="verify"/> is injected so tests can drive the phase without FFmpeg.
		/// </summary>
		internal List<(int sourceIdx, int clipIdx, float sim, double offsetSec, Guid groupId)> RunPartialClipVisualGate(
			List<FileEntry> videos,
			List<(int sourceIdx, int clipIdx, float sim, double offsetSec, Guid groupId)> assignments,
			Func<FileEntry, FileEntry, double, (bool pass, float visualSim)> verify) {

			InitProgress(assignments.Count, T("Scan.Stage.PartialVisualVerify"));

			int beforeCount = assignments.Count;
			int dropped = 0;
			var verified = new ConcurrentBag<(int, int, float, double, Guid)>();
			try {
				// Storage-tuned degree, NOT MatchingParallelDegree: unlike the audio
				// fingerprint pass above (pure CPU over in-memory fingerprints), the visual
				// gate decodes frames live off disk via GetGrayFrames, so it must respect the
				// media-read cap that HDD users lower to avoid seek-thrash.
				Parallel.ForEach(assignments, new ParallelOptions {
					CancellationToken = cancelationTokenSource.Token,
					MaxDegreeOfParallelism = ParallelDegree
				}, a => {
					if (!pauseTokenSource.TryWaitWhilePaused(cancelationTokenSource.Token))
						return; // canceled while paused — the loop's token ends the remaining iterations

					// Files whose frame decoding previously failed - or took the whole process
					// down (#863: quarantined via the crash journal) - must not be decoded
					// again. Keep the assignment: exactly like the no-frames case inside
					// VerifyPartialClipVisually, the audio match alone decides.
					if (PartialVerifyDecodeBlocked(videos[a.sourceIdx], videos[a.clipIdx])) {
						verified.Add(a);
						IncrementProgress(System.IO.Path.GetFileName(videos[a.clipIdx].Path));
						return;
					}

					var (pass, visualSim) = verify(videos[a.sourceIdx], videos[a.clipIdx], a.offsetSec);
					if (pass) {
						verified.Add(a);
					}
					else {
						Interlocked.Increment(ref dropped);
						if (Settings.ExtendedFFToolsLogging)
							Logger.Instance.Info($"[Partial] Visual gate dropped {System.IO.Path.GetFileName(videos[a.clipIdx].Path)} in {System.IO.Path.GetFileName(videos[a.sourceIdx].Path)}: visualSim={visualSim:P1} (threshold {Settings.PartialClipVisualThreshold:P0})");
					}
					IncrementProgress(System.IO.Path.GetFileName(videos[a.clipIdx].Path));
				});
			}
			catch (OperationCanceledException) { }
			var kept = verified.OrderBy(a => a.Item1).ThenBy(a => a.Item2).ToList();
			Logger.Instance.Info($"Partial clip detection: visual gate kept {kept.Count}/{beforeCount} assignment(s), dropped {dropped}");
			return kept;
		}

		/// <summary>
		/// Clip-local times the visual check of a partial-clip match samples. The audio matched
		/// clip seconds [0, fingerprint length) against source seconds [offset, offset + that
		/// length), so the frames are taken inside that window, where the two videos are claimed
		/// to show the same thing. Sampling across the clip's whole video duration instead put
		/// every sample past the end of the source when the clip's audio is shorter than its
		/// video (#908). Avoids the window's very edges so intros/outros (often black or
		/// text-only) don't dominate the result. Empty when no video overlaps the window.
		/// </summary>
		internal static List<double> PartialClipVisualSampleTimes(double sourceSec, double clipSec, int clipFingerprintSeconds, double offsetSec) {
			double window = Math.Min(clipSec, sourceSec - offsetSec);
			if (clipFingerprintSeconds > 0)
				window = Math.Min(window, clipFingerprintSeconds);
			var times = new List<double>(3);
			if (window <= 0) return times;

			double[] fractions = window >= 9.0 ? new[] { 0.25, 0.50, 0.75 }
				: window >= 3.0 ? new[] { 0.33, 0.66 }
				: new[] { 0.5 };
			foreach (double f in fractions) {
				double t = window * f;
				if (t >= clipSec - 0.1 || offsetSec + t >= sourceSec - 0.1) continue;
				times.Add(t);
			}
			return times;
		}

		/// <summary>
		/// On-demand visual check for a partial-clip candidate. Decodes 1-3 frames from the
		/// clip and the source at the matched audio offset and compares them. Returns true
		/// when the average similarity meets <see cref="Settings.PartialClipVisualThreshold"/>;
		/// false when no frame pair could be decoded, since nothing confirmed the match. Uses
		/// pHash when <see cref="Settings.UsePHashing"/> is enabled, otherwise grayscale percent diff.
		/// Files whose decoding is blocked never get here (see <see cref="RunPartialClipVisualGate"/>).
		/// </summary>
		internal bool VerifyPartialClipVisually(FileEntry source, FileEntry clip, double offsetSec, out float visualSim) {
			visualSim = 0f;
			double sourceSec = (source.mediaInfo?.Duration ?? TimeSpan.Zero).TotalSeconds;
			double clipSec = (clip.mediaInfo?.Duration ?? TimeSpan.Zero).TotalSeconds;
			if (sourceSec <= 0 || clipSec <= 0) return true;

			List<double> clipTimes = PartialClipVisualSampleTimes(sourceSec, clipSec, clip.AudioFingerprint?.Length ?? 0, offsetSec);
			// No video overlaps the stretch the audio matched: there is nothing that could
			// confirm the match, so it is not confirmed. This used to fall through to "audio
			// alone decides" and passed pairs whose frames were never looked at (#908).
			if (clipTimes.Count == 0) return false;

			bool useP = Settings.UsePHashing;
			double threshold = Settings.PartialClipVisualThreshold;

			// Collect the usable sample times first so each file is decoded in a single
			// batched session instead of one decoder open per frame.
			var srcSampleTimes = clipTimes.Select(t => offsetSec + t).ToList();
			var clipSampleTimes = clipTimes;

			byte[]?[] srcFrames = Decode(source, srcSampleTimes), clipFrames = Decode(clip, clipSampleTimes);
			return ScorePartialClipFrames(srcFrames, clipFrames, useP, threshold, out visualSim);

			// Breadcrumbs around each decode: if the decoder takes the process down (#863),
			// the next scan quarantines the file that was in flight instead of dying on it
			// again. Same mechanism as the sampling phase (#861).
			byte[]?[] Decode(FileEntry file, List<double> times) {
				ScanCrashJournal.Begin(ScanCrashJournal.PhasePartialVerify, file.Path);
				try {
					return FfmpegEngine.GetGrayFrames(file.Path, times, Settings.ExtendedFFToolsLogging, cancelationTokenSource.Token);
				}
				finally {
					ScanCrashJournal.End();
				}
			}
		}

		/// <summary>
		/// Compares the frames the visual gate decoded, pair by pair, and passes when their average
		/// similarity meets <paramref name="threshold"/>. Pairs with a missing frame are skipped.
		/// When no pair could be compared at all, the match is not confirmed: this used to return
		/// true ("audio alone decides"), so a pair whose frames all failed to decode was reported
		/// as visually confirmed. Same rule as an audio match with no video to compare (#908).
		/// </summary>
		internal static bool ScorePartialClipFrames(byte[]?[] srcFrames, byte[]?[] clipFrames, bool usePHash, double threshold, out float visualSim) {
			visualSim = 0f;
			int comparisons = 0;
			float simSum = 0f;
			for (int i = 0; i < Math.Min(srcFrames.Length, clipFrames.Length); i++) {
				byte[]? srcFrame = srcFrames[i];
				byte[]? clipFrame = clipFrames[i];
				if (srcFrame == null || clipFrame == null) continue;

				float pairSim;
				if (usePHash) {
					ulong hSrc = pHash.PerceptualHash.ComputePHashFromGray32x32(srcFrame);
					ulong hClip = pHash.PerceptualHash.ComputePHashFromGray32x32(clipFrame);
					pHash.PHashCompare.IsDuplicateByPercent(hSrc, hClip, out pairSim, threshold, strict: true);
				}
				else {
					float diff = GrayBytesUtils.PercentageDifference(srcFrame, clipFrame);
					pairSim = 1f - diff;
				}
				simSum += pairSim;
				comparisons++;
			}

			if (comparisons == 0) return false;
			visualSim = simSum / comparisons;
			return visualSim >= threshold;
		}

		/// <summary>
		/// Resolves overlapping partial-clip matches into deterministic group assignments.
		/// Matches are processed in (sourceIdx ASC, clipIdx ASC) order - since callers sort
		/// videos by duration descending, this means each clip is bound to the longest
		/// source that contains it. Subsequent matches for an already-assigned clip are
		/// dropped, and their would-be source is omitted unless it has unclaimed clips of
		/// its own. This prevents singleton groups in the output.
		/// </summary>
		internal static List<(int sourceIdx, int clipIdx, float sim, double offsetSec, Guid groupId)>
			AssignPartialClipGroups(IEnumerable<(int sourceIdx, int clipIdx, float sim, double offsetSec)> matches) {
			var sourceGroupId = new Dictionary<int, Guid>();
			var assignedClips = new HashSet<int>();
			var assignments = new List<(int, int, float, double, Guid)>();

			foreach (var (si, ci, sim, offsetSec) in matches.OrderBy(m => m.sourceIdx).ThenBy(m => m.clipIdx)) {
				if (!assignedClips.Add(ci)) continue;

				if (!sourceGroupId.TryGetValue(si, out Guid groupId)) {
					groupId = Guid.NewGuid();
					sourceGroupId[si] = groupId;
				}
				assignments.Add((si, ci, sim, offsetSec, groupId));
			}
			return assignments;
		}

		/// <summary>
		/// Slides <paramref name="shorter"/> over <paramref name="longer"/> and returns the
		/// best average Hamming similarity (0–1) and the offset (in seconds / blocks) at which
		/// it occurs.  Uses SIMD-accelerated XOR where available and skips offsets early when
		/// the accumulated Hamming distance already exceeds what could beat the current best.
		/// </summary>
		/// <param name="minSim">Minimum similarity the caller cares about (e.g. the user threshold).
		/// Offsets that cannot reach this value are skipped via early exit.</param>
		internal static (float similarity, int offsetBlocks) SlidingWindowCompare(uint[] shorter, uint[] longer, float minSim = 0f) {
			int lenS = shorter.Length;
			int lenL = longer.Length;
			int maxOffset = lenL - lenS;
			int totalBitsCapacity = lenS * 32;
			if (lenS == 0)
				return (0f, 0);

			// The bit budget comes from the same float expression the result is reported in,
			// so a pair the caller's "similarity >= threshold" check accepts is never cut off
			// early. Deriving it as (int)((1 - minSim) * capacity) truncated 31.99 to 31 bits
			// at 80% on a 160-bit fingerprint and rejected the exact-threshold match.
			int thresholdBits = MaxDifferingBits(minSim, totalBitsCapacity);
			int bestBits = int.MaxValue;
			int bestOffset = 0;

			for (int offset = 0; offset <= maxOffset; offset++) {
				// Only strictly fewer differing bits can beat the current best, which keeps
				// the earliest offset on ties.
				int maxAllowedBits = Math.Min(thresholdBits, bestBits - 1);
				if (maxAllowedBits < 0)
					break; // nothing left can qualify (or the best is already a perfect match)

				int totalBits = HammingDistance(shorter, longer, offset, lenS, maxAllowedBits);

				if (totalBits > maxAllowedBits)
					continue; // early exit triggered inside HammingDistance

				bestBits = totalBits;
				bestOffset = offset;
			}

			return bestBits == int.MaxValue
				? (0f, 0)
				: (HammingSimilarity(bestBits, totalBitsCapacity), bestOffset);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		static float HammingSimilarity(int differingBits, int capacity) => 1f - (float)differingBits / capacity;

		/// <summary>
		/// The largest number of differing bits whose <see cref="HammingSimilarity"/> still meets
		/// <paramref name="minSim"/>; -1 when not even an identical window does.
		/// </summary>
		internal static int MaxDifferingBits(float minSim, int capacity) {
			if (minSim <= 0f)
				return capacity;
			int bits = Math.Clamp((int)((1d - minSim) * capacity), 0, capacity);
			while (bits < capacity && HammingSimilarity(bits + 1, capacity) >= minSim)
				bits++;
			while (bits >= 0 && HammingSimilarity(bits, capacity) < minSim)
				bits--;
			return bits;
		}

		/// <summary>
		/// Computes the Hamming distance (total differing bits) between
		/// <paramref name="a"/>[0..len) and <paramref name="b"/>[offset..offset+len).
		/// Uses 256-bit or 128-bit SIMD for the XOR when hardware support is available.
		/// Returns early (with a value &gt; <paramref name="maxAllowedBits"/>) when the
		/// running total exceeds the budget, avoiding unnecessary work on non-matching offsets.
		/// </summary>
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		static int HammingDistance(uint[] a, uint[] b, int offset, int len, int maxAllowedBits) {
			int totalBits = 0;
			int k = 0;

			// --- Vector256 path (8 × uint per iteration) ---
			if (Vector256.IsHardwareAccelerated && len >= 8) {
				ref uint aRef = ref MemoryMarshal.GetArrayDataReference(a);
				ref uint bRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(b), offset);

				for (; k + 8 <= len; k += 8) {
					var va = Vector256.LoadUnsafe(ref aRef, (nuint)k);
					var vb = Vector256.LoadUnsafe(ref bRef, (nuint)k);
					// Popcount over 64-bit lanes: half the PopCount calls of per-uint
					// counting. (Vector256.PopCount still has no hardware path here.)
					var xored = (va ^ vb).AsUInt64();

					totalBits += BitOperations.PopCount(xored.GetElement(0))
							   + BitOperations.PopCount(xored.GetElement(1))
							   + BitOperations.PopCount(xored.GetElement(2))
							   + BitOperations.PopCount(xored.GetElement(3));

					if (totalBits > maxAllowedBits) return totalBits;
				}
			}
			// --- Vector128 path (4 × uint per iteration, e.g. ARM NEON) ---
			else if (Vector128.IsHardwareAccelerated && len >= 4) {
				ref uint aRef = ref MemoryMarshal.GetArrayDataReference(a);
				ref uint bRef = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(b), offset);

				for (; k + 4 <= len; k += 4) {
					var va = Vector128.LoadUnsafe(ref aRef, (nuint)k);
					var vb = Vector128.LoadUnsafe(ref bRef, (nuint)k);
					var xored = (va ^ vb).AsUInt64();

					totalBits += BitOperations.PopCount(xored.GetElement(0))
							   + BitOperations.PopCount(xored.GetElement(1));

					if (totalBits > maxAllowedBits) return totalBits;
				}
			}

			// --- Scalar remainder ---
			for (; k < len; k++) {
				totalBits += BitOperations.PopCount(a[k] ^ b[offset + k]);
			}

			return totalBits;
		}

		/// <summary>
		/// Ceiling for one group's pairwise similarity matrix in <see cref="SplitDaisyChainGroups"/>;
		/// groups whose matrix would exceed it are kept as found. Tests lower it to
		/// exercise the skip path without building a six-figure group.
		/// </summary>
		internal long daisyChainMatrixBudgetBytes = DaisyChainSplitter.DefaultMatrixBudgetBytes;

		/// <summary>
		/// Post-processes duplicate groups to break apart "daisy chains" where transitive
		/// merging created groups containing items that aren't actually similar to each other.
		/// For each group with 3+ members, builds a pairwise similarity graph, then
		/// iteratively prunes members that are similar to fewer than half the group.
		/// Pruned items are re-clustered into their own groups if they still have matches.
		/// The graph work lives in <see cref="DaisyChainSplitter"/>: a bit-packed triangle
		/// filled in parallel, so a group of tens of thousands of members (a loose threshold
		/// on a homogeneous image library, #901) is validated in seconds instead of
		/// aborting the scan on a <c>bool[n, n]</c> that could not be allocated at all.
		/// </summary>
		internal void SplitDaisyChainGroups() {
			// Build a fast lookup from path -> FileEntry for re-comparing pairs.
			var dbLookup = new Dictionary<string, FileEntry>(
				CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
			foreach (FileEntry fe in DatabaseUtils.Database)
				dbLookup[fe.Path] = fe;

			// Group duplicates by GroupId; only process groups with 3+ members.
			var groups = Duplicates
				.GroupBy(d => d.GroupId)
				.Select(g => g.ToList())
				.Where(g => g.Count >= 3)
				.ToList();

			if (groups.Count == 0) return;

			// Progress: one step per filled matrix row. A single huge group would
			// otherwise sit at "100% comparing duplicates" for minutes with no sign of
			// life, which is how #901 looked to its reporter right before the abort.
			int rowTotal = 0;
			foreach (var g in groups)
				rowTotal += g.Count - 1;
			InitProgress(rowTotal, T("Scan.Stage.ValidatingGroups"));

			int groupsSplit = 0;
			int itemsRemoved = 0;
			int groupsSkipped = 0;
			int parallelism = MatchingParallelDegree;
			CancellationToken cancellationToken = cancelationTokenSource.Token;

			try {
				foreach (var members in groups) {
					int n = members.Count;

					// Resolve FileEntry for each member; skip group if any entry is missing
					// or lacks a compare snapshot (defensive — all visual duplicates stem
					// from the snapshot-validated scan list).
					var entries = new FileEntry[n];
					bool allFound = true;
					for (int i = 0; i < n; i++) {
						if (!dbLookup.TryGetValue(members[i].Path, out var fe) || fe.compareGray == null) {
							allFound = false;
							break;
						}
						entries[i] = fe;
					}
					if (!allFound) continue;

					string progressPath = members[0].Path;
					if (n >= 1000)
						Logger.Instance.Info($"Daisy-chain validation: checking a group of {n:N0} items ({(long)n * (n - 1) / 2:N0} pairs, {PairBitMatrix.EstimateBytes(n) / (1024 * 1024):N0} MB pair matrix)");

					var result = DaisyChainSplitter.Split(
						n,
						(i, j) => IsDuplicateForGrouping(entries[i], entries[j]),
						parallelism,
						daisyChainMatrixBudgetBytes,
						cancellationToken,
						onRowDone: () => IncrementProgress(progressPath));

					if (result.Skipped) {
						groupsSkipped++;
						Logger.Instance.Warn($"Daisy-chain validation: a group of {n:N0} items was kept as found because its pair matrix ({result.MatrixBytes / (1024 * 1024):N0} MB) exceeds the {daisyChainMatrixBudgetBytes / (1024 * 1024):N0} MB budget. A group this large usually means the similarity threshold ({Settings.Percent}%) admits most of the library; raise it and compare again.");
						for (int i = 0; i < n - 1; i++)
							IncrementProgress(progressPath);
						continue;
					}
					if (!result.Changed) continue;

					groupsSplit++;
					foreach (int[] group in result.Groups) {
						var groupId = Guid.NewGuid();
						foreach (int idx in group)
							members[idx].GroupId = groupId;
					}
					foreach (int idx in result.Removed) {
						Duplicates.Remove(members[idx]);
						itemsRemoved++;
					}
				}
			}
			catch (OperationCanceledException) {
				// Stop pressed mid-validation: StartCompare sees the cancelled token and
				// aborts, so the partially validated groups never reach the user.
				return;
			}

			if (groupsSplit > 0 || groupsSkipped > 0)
				Logger.Instance.Info($"Daisy-chain validation: split {groupsSplit} group(s), removed {itemsRemoved} singleton item(s){(groupsSkipped > 0 ? $", skipped {groupsSkipped} oversized group(s)" : string.Empty)}");
		}

		void LogGroupStatistics() {
			var groupSizes = Duplicates
				.GroupBy(d => d.GroupId)
				.Select(g => g.Count())
				.ToList();
			if (groupSizes.Count == 0) return;
			int totalItems = groupSizes.Sum();
			int maxSize = groupSizes.Max();
			double avgSize = groupSizes.Average();
			int groupsOver5 = groupSizes.Count(s => s > 5);
			int groupsOver10 = groupSizes.Count(s => s > 10);
			Logger.Instance.Info($"Group statistics: {groupSizes.Count} groups, {totalItems} items, " +
				$"avg size {avgSize:F1}, max size {maxSize}, " +
				$"groups with >5 items: {groupsOver5}, >10 items: {groupsOver10}");
		}

		/// <summary>Removes the entries of deleted and unreadable files. Do not call during a scan.</summary>
		/// <returns>How many entries were removed and how many stayed because their drive is not connected.</returns>
		public Task<(int Removed, int Offline)> CleanupDatabase() =>
			Task.Run(() => DatabaseUtils.CleanupDatabase(preserveDeletedContentMemory: Settings.RememberDeletedContent));
		public static void ClearDatabase() => DatabaseUtils.ClearDatabase();

		// A "ghost" is an entry whose file is gone from a currently-MOUNTED drive and that carries
		// no comparable data at all — no usable frame hash and no audio fingerprint. Unlike a
		// tombstone (missing file WITH fingerprints, kept when RememberDeletedContent is on so a
		// re-download is recognized), a ghost can never match anything and can never heal (the
		// file is gone), so it is pure dead weight iterated by every scan. Offline drives are
		// excluded, same discipline as PathIsTombstone: their files may still exist.
		static bool IsGhostEntry(FileEntry e, DriveCheck drives) =>
			!e.HasComparableData() && drives.Look(e.Path) == DriveCheck.State.Deleted;
		/// <summary>Counts what <see cref="PruneGhostEntries"/> would remove (read-only preview).</summary>
		public static int CountGhostEntries() {
			var drives = new DriveCheck();
			int n = 0;
			foreach (var e in DatabaseUtils.Database)
				if (IsGhostEntry(e, drives)) n++;
			return n;
		}
		/// <summary>Removes ghost entries and saves the database. Do not call during a scan.</summary>
		public static int PruneGhostEntries() {
			var drives = new DriveCheck();
			var ghosts = new List<FileEntry>();
			foreach (var e in DatabaseUtils.Database)
				if (IsGhostEntry(e, drives)) ghosts.Add(e);
			foreach (var g in ghosts)
				DatabaseUtils.Database.Remove(g);
			if (ghosts.Count > 0)
				DatabaseUtils.SaveDatabase();
			Logger.Instance.Info($"Pruned {ghosts.Count:N0} ghost entries (file missing on a mounted drive, no comparable fingerprint data).");
			return ghosts.Count;
		}
		/// <summary>
		/// Number of database entries whose path lies under <paramref name="folderPath"/> —
		/// the "N files known" a setup screen can show instantly, before any folder walk.
		/// </summary>
		public static int CountDatabaseEntriesUnder(string folderPath) {
			if (string.IsNullOrWhiteSpace(folderPath)) return 0;
			string prefix = folderPath.EndsWith(Path.DirectorySeparatorChar) || folderPath.EndsWith(Path.AltDirectorySeparatorChar)
				? folderPath
				: folderPath + Path.DirectorySeparatorChar;
			var comparison = CoreUtils.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
			int n = 0;
			foreach (var e in DatabaseUtils.Database)
				if (e.Path.StartsWith(prefix, comparison)) n++;
			return n;
		}
		/// <summary>Total number of entries in the fingerprint database.</summary>
		public static int DatabaseEntryCount => DatabaseUtils.Database.Count;

		public static bool ExportDataBaseToJson(string jsonFile, JsonSerializerOptions options) => DatabaseUtils.ExportDatabaseToJson(jsonFile, options);
		public static bool ImportDataBaseFromJson(string jsonFile, JsonSerializerOptions options) => DatabaseUtils.ImportDatabaseFromJson(jsonFile, options);

		/// <summary>
		/// Extracts a single JPEG thumbnail from a video or image file on demand.
		/// Intended for web endpoints that need higher resolution than the default 100px scan thumbnails.
		/// </summary>
		/// <param name="filePath">Absolute path to the media file.</param>
		/// <param name="position">Seek position (ignored for images).</param>
		/// <param name="maxWidth">Target width in pixels. 0 = original resolution.</param>
		/// <returns>JPEG bytes, or null on failure.</returns>
		public static byte[]? ExtractThumbnailJpeg(string filePath, TimeSpan position, int maxWidth = 0, int jpegQuality = 0) {
			if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return null;

			bool isImage = IsImageExtension(Path.GetExtension(filePath));
			return FfmpegEngine.GetThumbnail(new FfmpegSettings {
				File = filePath,
				Position = isImage ? TimeSpan.Zero : position,
				GrayScale = 0,
				Fullsize = (byte)(maxWidth == 0 ? 1 : 0),
				MaxWidth = maxWidth,
				JpegQuality = jpegQuality,
				SoftwareDecodeOnly = isImage,
			}, false);
		}

		static bool IsImageExtension(string ext) =>
			ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
			ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
			ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
			ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase) ||
			ext.Equals(".gif", StringComparison.OrdinalIgnoreCase) ||
			ext.Equals(".webp", StringComparison.OrdinalIgnoreCase) ||
			ext.Equals(".tiff", StringComparison.OrdinalIgnoreCase) ||
			ext.Equals(".tif", StringComparison.OrdinalIgnoreCase);

		/// <summary>
		/// Whether an item should be (re)processed for thumbnails. Items with no thumbnails
		/// load on first pass; items whose sole image is the NoThumbnailImage placeholder
		/// represent a prior extraction failure and must remain eligible for explicit retry,
		/// otherwise a "Load thumbnails for group" click silently no-ops on the very items
		/// the user is trying to recover (issue #748).
		/// </summary>
		internal static bool ShouldRetryThumbnails(DuplicateItem item, byte[]? placeholder, int requiredWidth = 0) {
			if (item.ImageList == null || item.ImageList.Count == 0) return true;
			if (placeholder != null && item.ImageList.Count == 1 && ReferenceEquals(item.ImageList[0], placeholder)) return true;
			// Explicit reloads also refresh thumbnails extracted at a smaller width than
			// the current setting (issue #777). Width 0 = unknown (older backups) — those
			// stay as-is rather than forcing a re-extract of everything.
			if (requiredWidth > 0 && item.ThumbnailWidth > 0 && item.ThumbnailWidth < requiredWidth) return true;
			return false;
		}

		/// <summary>
		/// The frame sample positions are populated during scan setup. When results are restored
		/// from a saved backup without running a scan, the list is empty, so video thumbnail
		/// re-extraction would sample zero frames and yield placeholders only (issue #775).
		/// Rebuild it on demand from the configured thumbnail count.
		/// </summary>
		internal void EnsureThumbnailPositions() {
			if (positionList.Count > 0) return;
			positionList.AddRange(BuildSamplePositions(Settings.ThumbnailCount));
		}

		/// <summary>
		/// One thumbnail per sampled position of a video. A position that cannot be read gets an empty entry,
		/// so that the files of a group still show the same moments side by side. When none can be read, the
		/// placeholder is all there is, and <see cref="DuplicateItem.ThumbnailWidth"/> is 0.
		/// </summary>
		(List<byte[]> Images, List<TimeSpan> Timestamps) ExtractVideoThumbnails(DuplicateItem entry, int maxDim) {
			var images = new List<byte[]>(positionList.Count);
			var timestamps = new List<TimeSpan>(positionList.Count);
			int failed = 0;
			foreach (float position in positionList) {
				var timestamp = TimeSpan.FromSeconds(entry.Duration.TotalSeconds * position);
				byte[]? image = FfmpegEngine.ExtractThumbnailJpeg(entry.Path, timestamp, maxDim, Settings.ExtendedFFToolsLogging);
				if (image == null || image.Length == 0) {
					failed++;
					Logger.Instance.Warn($"Failed extracting thumbnail at {timestamp} for '{entry.Path}', skipping that position.");
				}
				images.Add(image ?? []);
				timestamps.Add(timestamp);
			}
			entry.ThumbnailWidth = failed < positionList.Count ? maxDim : 0;
			if (failed == positionList.Count) {
				Logger.Instance.Warn($"Using placeholder for '{entry.Path}' — all {positionList.Count} sample position(s) failed.");
				return NoThumbnailImage != null ? ([NoThumbnailImage], [TimeSpan.Zero]) : ([], []);
			}
			if (failed > 0)
				Logger.Instance.Warn($"Loaded {positionList.Count - failed}/{positionList.Count} thumbnail(s) for '{entry.Path}' ({failed} position(s) failed).");
			return (images, timestamps);
		}

		public async Task RetrieveThumbnailsForItems(IEnumerable<DuplicateItem> items) {
			// Explicit reloads also refresh thumbnails whose extraction width is below the
			// current setting (issue #777); the automatic post-scan pass does not.
			int requiredWidth = Settings.ThumbnailMaxWidth > 0 ? Settings.ThumbnailMaxWidth : 100;
			var dupList = items.Where(d => ShouldRetryThumbnails(d, NoThumbnailImage, requiredWidth)).ToList();
			if (dupList.Count == 0) {
				Logger.Instance.Info("Explicit thumbnail retry: nothing to do (all selected items already have up-to-date thumbnails).");
				return;
			}
			EnsureThumbnailPositions();
			Logger.Instance.Info($"Explicit thumbnail retry: starting for {dupList.Count} item(s).");
			int loaded = 0, placeholders = 0, skippedMissing = 0;
			try {
				await ForEachResultPerDrive(dupList, CancellationToken.None, (entry, cancellationToken) => {
					List<byte[]>? list = null;
					bool needsThumbnails = !Settings.IncludeMissingFiles || File.Exists(entry.Path);
					List<TimeSpan>? timeStamps = null;
					int maxDim = Settings.ThumbnailMaxWidth > 0 ? Settings.ThumbnailMaxWidth : 100;

					if (!needsThumbnails) {
						// Missing on disk (a deleted or offline entry included via IncludeMissingFiles):
						// nothing can be extracted. Items without any thumbnails get the shared
						// placeholder; items that already have some (width-upgrade retries) keep them.
						// Never fall through — SetThumbnails with null timestamps stored a null list
						// that consumers dereference (and tripped the Debug.Assert below).
						Interlocked.Increment(ref skippedMissing);
						if (entry.ImageList is not { Count: > 0 } && NoThumbnailImage != null) {
							entry.ThumbnailWidth = 0;
							entry.SetThumbnails(new List<byte[]> { NoThumbnailImage }, new List<TimeSpan> { TimeSpan.Zero });
						}
						return ValueTask.CompletedTask;
					}
					if (entry.IsImage) {
						timeStamps = new(0);
						list = new List<byte[]>(1);
						var b = ExtractThumbnailJpeg(entry.Path, TimeSpan.Zero, maxDim);
						if (b == null || b.Length == 0) {
							Logger.Instance.Warn($"Failed loading image from file: '{entry.Path}'.");
							return ValueTask.CompletedTask;
						}
						list.Add(b);
						entry.ThumbnailWidth = maxDim;
						Interlocked.Increment(ref loaded);
					}
					else {
						(list, timeStamps) = ExtractVideoThumbnails(entry, maxDim);
						if (entry.ThumbnailWidth > 0)
							Interlocked.Increment(ref loaded);
						else
							Interlocked.Increment(ref placeholders);
					}
					Debug.Assert(timeStamps != null);
					entry.SetThumbnails(list ?? (NoThumbnailImage != null ? new() { NoThumbnailImage } : new()), timeStamps!);

					return ValueTask.CompletedTask;
				});
			}
			catch (OperationCanceledException) { }
			Logger.Instance.Info($"Explicit thumbnail retry complete: {loaded} fully loaded, {placeholders} placeholder, {skippedMissing} skipped (missing on disk).");
		}
		public async void RetrieveThumbnails() {
			var dupList = Duplicates.Where(d => ShouldRetryThumbnails(d, NoThumbnailImage)).ToList();
			int total = dupList.Count;
			int done = 0;
			int lastNotified = 0;
			int loaded = 0, placeholders = 0, skippedMissing = 0;
			Logger.Instance.Info($"Thumbnail loading: starting for {total} item(s).");

			var totalSw = Stopwatch.StartNew();
			var sw = Stopwatch.StartNew();
			try {
				await ForEachResultPerDrive(dupList, cancelationTokenSource.Token, (entry, cancellationToken) => {
					List<byte[]>? list = null;
					bool needsThumbnails = !Settings.IncludeMissingFiles || File.Exists(entry.Path);
					List<TimeSpan>? timeStamps = null;

					int current = Interlocked.Increment(ref done);
					if (sw.ElapsedMilliseconds > 300)
						if (Interlocked.Exchange(ref lastNotified, current) < current) {
							sw.Restart(); // only this thread resets the stopwatch
							ThumbnailProgress?.Invoke(current, total);
						}

					int maxDim = Settings.ThumbnailMaxWidth > 0 ? Settings.ThumbnailMaxWidth : 100;

					if (!needsThumbnails) {
						// Missing on disk (a deleted or offline entry included via IncludeMissingFiles):
						// nothing can be extracted. Items without any thumbnails get the shared
						// placeholder; items that already have some (width-upgrade retries) keep them.
						// Never fall through — SetThumbnails with null timestamps stored a null list
						// that consumers dereference (and tripped the Debug.Assert below).
						Interlocked.Increment(ref skippedMissing);
						if (entry.ImageList is not { Count: > 0 } && NoThumbnailImage != null) {
							entry.ThumbnailWidth = 0;
							entry.SetThumbnails(new List<byte[]> { NoThumbnailImage }, new List<TimeSpan> { TimeSpan.Zero });
						}
						return ValueTask.CompletedTask;
					}
					if (entry.IsImage) {
						//For images it doesn't make sense to load the actual image more than once
						timeStamps = new(0);
						list = new List<byte[]>(1);
						var b = ExtractThumbnailJpeg(entry.Path, TimeSpan.Zero, maxDim);
						if (b == null || b.Length == 0) {
							Logger.Instance.Warn($"Failed loading image from file: '{entry.Path}'.");
							return ValueTask.CompletedTask;
						}
						list.Add(b);
						entry.ThumbnailWidth = maxDim;
						Interlocked.Increment(ref loaded);
					}
					else {
						(list, timeStamps) = ExtractVideoThumbnails(entry, maxDim);
						if (entry.ThumbnailWidth > 0)
							Interlocked.Increment(ref loaded);
						else
							Interlocked.Increment(ref placeholders);
					}
					Debug.Assert(timeStamps != null);
					entry.SetThumbnails(list ?? (NoThumbnailImage != null ? new() { NoThumbnailImage } : new()), timeStamps!);

					return ValueTask.CompletedTask;
				});
			}
			catch (OperationCanceledException) { }
			Logger.Instance.Info($"Thumbnail loading complete: {loaded} fully loaded, {placeholders} placeholder, {skippedMissing} skipped (missing on disk) in {totalSw.Elapsed.TotalSeconds:F1}s.");
			ThumbnailsRetrieved?.Invoke(this, new EventArgs());
		}

		/// <summary>
		/// Fetches the 224x224 RGB frame for an image and queues it for embedding when the
		/// sink still needs it. Failures are non-fatal: the image just stays without an
		/// embedding and the AI pass abstains for it.
		/// </summary>
		static void TryQueueImageEmbeddingFrame(FileEntry imageFile, AI.IEmbeddingFrameSink? embeddingSink, bool extendedLogging, CancellationToken cancelToken) {
			if (embeddingSink?.WantsEmbedding(imageFile, 0) != true)
				return;
			byte[]? rgb = FfmpegEngine.GetThumbnail(new FfmpegSettings {
				File = imageFile.Path,
				Position = TimeSpan.Zero,
				Rgb224 = true,
				SoftwareDecodeOnly = true,
			}, extendedLogging, out _, cancelToken);
			if (rgb != null)
				embeddingSink.SubmitFrame(imageFile, 0, rgb);
		}

		static bool GetGrayBytesFromImage(FileEntry imageFile, bool useExifIfAvailable, bool extendedLogging, AI.IEmbeddingFrameSink? embeddingSink = null, CancellationToken cancelToken = default) {
			try {
				// Decode through FFmpeg — the same pipeline videos use — so image and video
				// gray bytes share identical grayscale conversion and scaling.
				byte[]? grayBytes;
				// RGB frame from the combined CLI fallback; submitted only after the
				// dark check below, so failed/too-dark images stay without an embedding
				// exactly like on the two-call path.
				byte[]? pendingRgb = null;
				bool rgbFromCombinedCall = false;
				bool timedOut = false;
				int width, height;
				if (!FfmpegEngine.TryGetImageInfoAndGrayBytes(imageFile.Path, out grayBytes, out width, out height, extendedLogging, cancelToken)) {
					// CLI fallback. Read dimensions straight from the file header first: some
					// PNGs trip FFprobe's demuxer with a bogus "chunk too big" error (#805),
					// and the header carries the dimensions without decoding. Only fall back
					// to FFprobe when the header reader doesn't recognise the format.
					if (!ImageHeader.TryGetDimensions(imageFile.Path, out width, out height)) {
						MediaInfo? info = FFProbeEngine.GetMediaInfo(imageFile.Path, extendedLogging, out timedOut, cancelToken);
						if (timedOut) {
							// Going on would store the image without its dimensions for good.
							imageFile.MarkSamplingFailed(timedOut);
							return false;
						}
						// Largest stream, not the first: tiled HEIFs expose dozens of streams
						// (grid tiles, previews, aux maps) and the first is a single tile,
						// whose aspect ratio has nothing to do with the photo's (#869).
						var stream = info?.Streams?.Where(s => s.Width > 0 && s.Height > 0)
							.OrderByDescending(s => (long)s.Width * s.Height).FirstOrDefault();
						width = stream?.Width ?? 0;
						height = stream?.Height ?? 0;
					}
					if (embeddingSink?.WantsEmbedding(imageFile, 0) == true &&
						string.IsNullOrWhiteSpace(FfmpegEngine.CustomFFArguments)) {
						// Embedding wanted too: fetch gray + RGB in one decode instead of two.
						(grayBytes, pendingRgb) = FfmpegEngine.GetGrayAndRgb224Cli(imageFile.Path, TimeSpan.Zero, softwareDecodeOnly: true, extendedLogging, out timedOut, cancelToken);
						rgbFromCombinedCall = true;
					}
					else {
						grayBytes = FfmpegEngine.GetThumbnail(new FfmpegSettings {
							File = imageFile.Path,
							Position = TimeSpan.Zero,
							GrayScale = 1,
							SoftwareDecodeOnly = true,
						}, extendedLogging, out timedOut, cancelToken);
					}
				}

				if (grayBytes == null) {
					imageFile.MarkSamplingFailed(timedOut);
					return false;
				}

				imageFile.mediaInfo = new MediaInfo {
					Streams = new[] {
							new MediaInfo.StreamInfo {Height = height, Width = width}
						}
				};

				// Extract EXIF capture date if enabled
				if (useExifIfAvailable) {
					if (ExifReader.TryGetDateTaken(imageFile.Path, out DateTime exifDate)) {
						imageFile.DateCreated = exifDate;
					}
					else {
						// HEIC/HEIF carry the date in the container instead; read it via FFprobe.
						string ext = Path.GetExtension(imageFile.Path);
						if (ext.Equals(".heic", StringComparison.OrdinalIgnoreCase) ||
							ext.Equals(".heif", StringComparison.OrdinalIgnoreCase)) {
							var creationTime = FFProbeEngine.GetCreationTime(imageFile.Path, cancelToken);
							if (creationTime.HasValue)
								imageFile.DateCreated = creationTime.Value;
						}
					}
				}

				if (BlackBars.AreTooDark([grayBytes])) {
					imageFile.Flags.Set(EntryFlags.TooDark);
					Logger.Instance.Warn($"Graybytes too dark of: {imageFile.Path}");
					return false;
				}

				imageFile.grayBytes.Add(0, grayBytes);
				if (rgbFromCombinedCall) {
					// The RGB frame came out of the same decode; a null here means the RGB
					// branch failed — non-fatal, the AI pass abstains (no second attempt:
					// the native path already failed for this file and the CLI just ran).
					if (pendingRgb != null && embeddingSink?.WantsEmbedding(imageFile, 0) == true)
						embeddingSink.SubmitFrame(imageFile, 0, pendingRgb);
				}
				else {
					TryQueueImageEmbeddingFrame(imageFile, embeddingSink, extendedLogging, cancelToken);
				}
				return true;
			}
			catch (Exception ex) when (ex is not OperationCanceledException) {
				Logger.Instance.Error(
					$"Exception, file: {imageFile.Path}, reason: {ex.Message}, stacktrace {ex.StackTrace}");
				imageFile.MarkSamplingFailed();
				return false;
			}
		}

		/// <summary>
		/// Marks the results whose file could not be read at every sampled moment, or at none when it was
		/// matched by its sound alone (<see cref="DuplicateFlags.Incomplete"/>).
		/// </summary>
		internal void MarkIncompleteFiles() {
			foreach (DuplicateItem item in Duplicates) {
				if (item.IsImage || !DatabaseUtils.Database.TryGetValue(FileEntry.CreateLookupKey(item.Path), out FileEntry? entry))
					continue;
				if (entry.Flags.Has(EntryFlags.ThumbnailError) ||
					positionList.Any(p => entry.grayBytes.TryGetValue(GetGrayBytesIndex(entry, p), out byte[]? gray) && gray == null))
					item.Flags |= DuplicateFlags.Incomplete;
			}
		}

		internal void HighlightBestMatches() {
			// One pass per group: find the best value per metric and mark every item
			// that ties it. Equivalent to the previous sort-and-walk-ties logic, but
			// without re-filtering the whole duplicate set per item and re-sorting per
			// metric, which was quadratic in the number of results.
			foreach (var group in Duplicates.GroupBy(d => d.GroupId)) {
				// What the header of a damaged file promises is no best value while a complete copy is there.
				IList<DuplicateItem> items = QualityRanker.PreferComplete(group.ToList(), d => d);
				// Groups are homogeneous: images are only ever compared with images.
				bool isImage = items[0].IsImage;

				if (!isImage) {
					TimeSpan bestDuration = items.Max(d => d.Duration);
					foreach (DuplicateItem d in items)
						if (d.Duration == bestDuration) d.IsBestDuration = true;
				}

				long bestSize = items.Min(d => d.SizeLong);
				foreach (DuplicateItem d in items)
					if (d.SizeLong == bestSize) d.IsBestSize = true;

				if (!isImage) {
					float bestFps = items.Max(d => d.Fps);
					foreach (DuplicateItem d in items)
						if (d.Fps == bestFps) d.IsBestFps = true;

					decimal bestBitRate = items.Max(d => d.BitRateKbs);
					foreach (DuplicateItem d in items)
						if (d.BitRateKbs == bestBitRate) d.IsBestBitRateKbs = true;

					int bestAudioSampleRate = items.Max(d => d.AudioSampleRate);
					foreach (DuplicateItem d in items)
						if (d.AudioSampleRate == bestAudioSampleRate) d.IsBestAudioSampleRate = true;

					decimal bestAudioBitRate = items.Max(d => d.AudioBitRateKbs);
					foreach (DuplicateItem d in items)
						if (d.AudioBitRateKbs == bestAudioBitRate) d.IsBestAudioBitRateKbs = true;

					int bestHdrRank = items.Max(d => d.HdrFormatRank);
					foreach (DuplicateItem d in items)
						if (d.HdrFormatRank == bestHdrRank) d.IsBestHdrFormat = true;
				}

				int bestFrameSize = items.Max(d => d.FrameSizeInt);
				foreach (DuplicateItem d in items)
					if (d.FrameSizeInt == bestFrameSize) d.IsBestFrameSize = true;
			}
		}

		public void Pause() {
			lock (scanLock) {
				if (!isScanning || cancelationTokenSource.IsCancellationRequested || pauseTokenSource.IsPaused) return;
				Logger.Instance.Info("Scan paused by user");
				ElapsedTimer.Stop();
				SearchTimer.Stop();
				pauseTokenSource.IsPaused = true;
				// Safe suspend point: flush completed work off the caller's (UI) thread so closing
				// the app while paused loses nothing. Files that were mid-processing when the pause
				// hit finish first (workers park at WaitWhilePaused between files) and land in the
				// next checkpoint or the final save.
				pauseFlush = Task.Run(FlushDatabase);
			}
		}

		public void Resume() {
			if (!isScanning || pauseTokenSource.IsPaused != true) return;
			Logger.Instance.Info("Scan resumed by user");
			ElapsedTimer.Start();
			SearchTimer.Start();
			pauseTokenSource.IsPaused = false;
		}

		/// <summary>
		/// Asks the running scan to stop. It raises <see cref="ScanAborted"/> once it has ended and
		/// saved its work; only then can the next scan start.
		/// </summary>
		public void Stop() {
			bool running;
			CancellationTokenSource cancel;
			PauseTokenSource pause;
			lock (scanLock)
				(running, cancel, pause) = (isScanning, cancelationTokenSource, pauseTokenSource);
			if (!running) {
				// No scan task is alive to observe the cancellation, so nothing would ever
				// raise ScanAborted. A frontend that still believes a scan is running (its
				// Stop was clickable) would otherwise wait on its busy overlay forever (#821)
				// — tell it the scan is over so it can reset.
				ScanAborted?.Invoke(this, new EventArgs());
				return;
			}
			Logger.Instance.Info("Scan stopped by user");
			// Cancel before resuming: workers parked in WaitWhilePaused observe the
			// cancelled token and throw instead of waking up and fully processing one
			// more file each (with a dead token that would poison its results).
			cancel.Cancel();
			pause.IsPaused = false;
		}
	}
}
