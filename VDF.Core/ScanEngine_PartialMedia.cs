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

using System.Linq;
using VDF.Core.AI;
using VDF.Core.Utils;

namespace VDF.Core {
	public sealed partial class ScanEngine {
		/// <summary>Whether the entry's fingerprint can take part in the audio partial-clip pass.</summary>
		internal static bool HasUsableAudioFingerprint(FileEntry e) =>
			!e.Flags.Has(EntryFlags.SilentAudioTrack) &&
			e.AudioFingerprint != null && e.AudioFingerprint.Length >= 2 &&
			// Older databases may still hold all-zero fingerprints from before the silence check.
			!IsSilentFingerprint(e.AudioFingerprint);

		/// <summary>What the last deferred fingerprinting did, for tests and diagnostics.</summary>
		internal (int Extracted, int GroupedSkipped) LastDeferredFingerprintCounts { get; private set; }
		internal int LastCoReadCount { get; private set; }

		/// <summary>How a deferred fingerprint is extracted; tests replace it to run without FFmpeg.</summary>
		internal Action<FileEntry, CancellationToken, Action<double>?> ExtractFingerprintForPartialPass =
			(entry, ct, onProgress) => ExtractAudioFingerprint(entry, ct, onProgress);

		/// <summary>
		/// Reads a file's AI partial keyframes while its audio is being fingerprinted. Both
		/// decode the whole file; run at the same time on the same file, the second reader is
		/// served from the OS file cache, so the file comes off the disk about once instead of
		/// twice (measured on a USB hard disk, 1.6 GB WMV: 7.6 s audio alone, 7.2 s keyframes
		/// alone, 8.0 s both at once). Separate phases read it twice, hours apart, by which time
		/// the cache holds other files.
		/// </summary>
		internal interface IKeyframeCoReader : IDisposable {
			bool NeedsSampling(FileEntry entry);
			void Sample(FileEntry entry);
			void TryCheckpoint();
		}

		sealed class DenseKeyframeCoReader : IKeyframeCoReader {
			readonly DenseKeyframeSampler sampler;
			readonly DenseEmbeddingStore store;
			int sampled;
			internal DenseKeyframeCoReader(ScanEngine engine, DenseEmbeddingStore store) {
				this.store = store;
				sampler = new DenseKeyframeSampler(engine, store);
			}
			public bool NeedsSampling(FileEntry entry) => sampler.NeedsSampling(entry);
			public void Sample(FileEntry entry) {
				Interlocked.Increment(ref sampled);
				sampler.GetOrSample(entry);
			}
			public void TryCheckpoint() => sampler.TryCheckpoint();
			public void Dispose() {
				sampler.Dispose();
				// The AI partial pass saves again with its keep-set; this save keeps the work if
				// the scan stops before that pass. Writing the sidecar takes minutes on a large
				// library, so only when something was read.
				if (sampled > 0)
					store.Save(keepOnly: null);
			}
		}

		/// <summary>
		/// Test override for the keyframe co-reader used by the deferred audio pass.
		/// </summary>
		internal Func<IKeyframeCoReader?>? CreateKeyframeCoReader;

		/// <summary>Eligible for the AI partial pass (same duration floor as <see cref="ScanForPartialDuplicatesVisual"/>).</summary>
		static bool QualifiesForAiPartial(FileEntry e) => (e.mediaInfo?.Duration.TotalSeconds ?? 0) >= 3;

		/// <summary>
		/// Deferred audio fingerprinting, at the start of the audio partial-clip pass. A
		/// fingerprint reads the whole file. Skip grouped videos that cannot be sources
		/// for any eligible clip. Other visual duplicates may have different soundtracks.
		/// Runs per drive with the gather pass's concurrency caps, honors pause and Stop, leaves
		/// crash-journal breadcrumbs, checkpoints through the progress reports, and saves the
		/// database at the end, also after a Stop: the compare's abort path does not save, and
		/// this work can take hours on a large library.
		/// </summary>
		DenseEmbeddingStore? FingerprintPartialCandidates() {
			bool retry = Settings.AlwaysRetryFailedSampling;
			int extracted = 0, coRead = 0;
			string label = T("Scan.Stage.AudioFingerprint");
			DenseEmbeddingStore? coReadStore = null;
			IKeyframeCoReader? keyframes = null;
			// Claim the stage before the candidate selection: the previous phase's label and
			// counters must not sit on screen while it runs (#865).
			InitProgress(1, label);
			try {
				var (candidates, existingGroups) = SelectPartialCandidates(DatabaseUtils.Database
					.Where(e => !e.invalid && !e.IsImage &&
						(HasUsableAudioFingerprint(e) || NeedsAudioFingerprint(e, true, retry))),
					includeAllGroupMembers: true);
				var clips = candidates.Where((_, index) => !existingGroups.ContainsKey(index))
					.Where(e => e.mediaInfo?.Duration.TotalSeconds >= 1).ToArray();
				var todo = candidates.Where((entry, i) => NeedsAudioFingerprint(entry, true, retry) &&
					(!existingGroups.ContainsKey(i) || HasEligibleAudioClip(entry, clips)) && File.Exists(entry.Path)).ToList();
				if (todo.Count > 0 && !cancelationTokenSource.IsCancellationRequested) {
					if (CreateKeyframeCoReader != null)
						keyframes = CreateKeyframeCoReader();
					else if (Settings.EnableAiPartialDetection) {
						coReadStore = DenseEmbeddingStore.Load();
						keyframes = new DenseKeyframeCoReader(this, coReadStore);
					}
					// Audio needs every eligible soundtrack, but the dense AI phase still
					// samples one member per group unless a folder rule is active.
					HashSet<FileEntry>? aiCandidates = null;
					if (keyframes != null) {
						var (videos, _) = SelectPartialCandidates(DatabaseUtils.Database
							.Where(e => !e.invalid && !e.IsImage && QualifiesForAiPartial(e)));
						aiCandidates = new HashSet<FileEntry>(videos, ReferenceEqualityComparer.Instance);
					}

					Logger.Instance.Info($"Partial clip detection: extracting {todo.Count:N0} audio fingerprint(s)...");
					InitProgress(todo.Count, label);
					RunPerDrive(todo, "Audio fingerprints", i => {
						if (!pauseTokenSource.TryWaitWhilePaused(cancelationTokenSource.Token))
							return;
						FileEntry entry = todo[i];
						string path = entry.Path;
						// The keyframes start first: the keyframe reader waits on the serialized
						// embedder, so it is the one that falls behind and reads from the cache.
						Task? keyframeRead = null;
						if (keyframes != null && aiCandidates!.Contains(entry) && keyframes.NeedsSampling(entry)) {
							// Long-running: the read blocks on I/O for the whole file; keep it off the pool.
							keyframeRead = Task.Factory.StartNew(() => keyframes.Sample(entry), CancellationToken.None,
								TaskCreationOptions.LongRunning, TaskScheduler.Default);
							Interlocked.Increment(ref coRead);
						}
						ScanCrashJournal.Begin(ScanCrashJournal.PhaseAudio, path);
						try {
							ExtractFingerprintForPartialPass(entry, cancelationTokenSource.Token,
								p => ReportProgress(path, label, (int)(p * 100), 100));
							Interlocked.Increment(ref extracted);
						}
						catch (OperationCanceledException) {
							throw;
						}
						catch (Exception ex) {
							Logger.Instance.Warn($"Partial clip detection: audio fingerprint failed for '{path}': {ex.Message}");
							entry.Flags.Set(EntryFlags.AudioFingerprintError);
							entry.AudioFingerprint = Array.Empty<uint>();
						}
						finally {
							ScanCrashJournal.End();
							// The slot is free only once both readers are done with the file.
							// Sample handles its own failures; a Stop surfaces as cancellation.
							try { keyframeRead?.GetAwaiter().GetResult(); }
							catch (OperationCanceledException) { }
							keyframes?.TryCheckpoint();
							IncrementProgress(Path.GetFileName(path));
						}
					});
				}
			}
			finally {
				keyframes?.Dispose();
				if (extracted > 0) {
					lock (checkpointLock) {
						try {
							DatabaseUtils.SaveDatabase();
						}
						catch (Exception ex) {
							Logger.Instance.Warn($"Saving the database after audio fingerprinting failed: {ex}");
						}
					}
				}
			}

			// Workers grew back to the drives' concurrency for this phase; keep a couple for the
			// visual gate and thumbnails, as after the gather pass.
			FFTools.FfmpegEngine.DecodeWorkers?.TrimIdle(2);
			int groupedSkipped = CountGroupedWithoutFingerprint(retry);
			LastDeferredFingerprintCounts = (extracted, groupedSkipped);
			LastCoReadCount = coRead;
			Logger.Instance.Info($"Partial clip detection: {extracted:N0} audio fingerprint(s) extracted" +
				(coRead > 0 ? $" ({coRead:N0} with their AI keyframes in the same read)" : "") +
				(groupedSkipped > 0
					? $"; {groupedSkipped:N0} grouped video(s) still without a fingerprint. A later compare-only run uses cached fingerprints only."
					: "."));
			return coReadStore;
		}

		bool HasEligibleAudioClip(FileEntry source, FileEntry[] clips) {
			double sourceSeconds = source.mediaInfo?.Duration.TotalSeconds ?? 0;
			if (sourceSeconds < 1)
				return false;

			// Find the first clip below the near-full-length cutoff in duration order.
			int lo = 0, hi = clips.Length;
			while (lo < hi) {
				int mid = lo + (hi - lo) / 2;
				if (clips[mid].mediaInfo!.Duration.TotalSeconds / sourceSeconds >= 0.95)
					lo = mid + 1;
				else
					hi = mid;
			}
			for (int i = lo; i < clips.Length; i++) {
				if (clips[i].mediaInfo!.Duration.TotalSeconds / sourceSeconds < Settings.PartialClipMinRatio)
					break;
				if (PassesFolderMatchGate(source, clips[i]))
					return true;
			}
			return false;
		}

		/// <summary>Grouped videos still without a fingerprint: the copies the deferred pass did not need to read.</summary>
		int CountGroupedWithoutFingerprint(bool retry) {
			var grouped = new HashSet<string>(Duplicates.Select(d => d.Path),
				CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
			return DatabaseUtils.Database.Count(e => !e.invalid && !e.IsImage &&
				grouped.Contains(e.Path) && NeedsAudioFingerprint(e, true, retry));
		}

		/// <summary>
		/// Runs <paramref name="process"/> for every index of <paramref name="entries"/> for the
		/// passes that read whole files off disk, all drives at once, each at its own concurrency
		/// (#857): the gather pass's caps, except that a local hard disk reads one file at a time
		/// (<see cref="DriveScanPlanner.UseOneStreamOnLocalSlowDrives"/>). A maximum parallelism
		/// of 1 keeps its documented promise of one file at a time. Returns when every drive is
		/// done or the scan was stopped.
		/// </summary>
		void RunPerDrive(List<FileEntry> entries, string logLabel, Action<int> process) {
			try {
				List<DriveScanGroup> driveGroups = DriveScanPlanner.PartitionByDrive(entries);
				int[][] groupIndexes = DriveScanPlanner.MapEntryIndexes(entries, driveGroups);
				if (Settings.MaxDegreeOfParallelism == 1) {
					foreach (int[] indexes in groupIndexes)
						foreach (int i in indexes) {
							cancelationTokenSource.Token.ThrowIfCancellationRequested();
							process(i);
						}
					return;
				}
				DriveScanPlanner.ClassifyGroups(driveGroups, Settings.DriveTypeOverrides,
					DriveScanPlanner.IsNetworkRoot,
					group => DriveScanPlanner.ProbeSeekLatencyMs(group.Entries),
					DriveScanPlanner.QueryHasSeekPenalty);
				DriveScanPlanner.AssignParallelism(driveGroups, Settings.MaxDegreeOfParallelism, Settings.HddMaxDegreeOfParallelism, Environment.ProcessorCount);
				DriveScanPlanner.UseOneStreamOnLocalSlowDrives(driveGroups);
				var driveTasks = new List<Task>(driveGroups.Count);
				for (int g = 0; g < driveGroups.Count; g++) {
					DriveScanGroup group = driveGroups[g];
					int[] indexes = groupIndexes[g];
					Logger.Instance.Info($"{logLabel}: drive '{group.Root}': {indexes.Length:N0} video(s), concurrency {group.DegreeOfParallelism} ({(group.SpeedClass == DriveSpeedClass.Fast ? "fast" : "slow")}, {group.ClassSource})");
					driveTasks.Add(Task.Run(() => Parallel.ForEach(indexes, new ParallelOptions {
						CancellationToken = cancelationTokenSource.Token,
						MaxDegreeOfParallelism = group.DegreeOfParallelism
					}, process)));
				}
				Task.WaitAll(driveTasks.ToArray());
			}
			catch (OperationCanceledException) { }
			catch (AggregateException ae) when (ae.Flatten().InnerExceptions.All(e => e is OperationCanceledException)) { }
		}
	}
}
