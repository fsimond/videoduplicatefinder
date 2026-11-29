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

		/// <summary>How a deferred fingerprint is extracted; tests replace it to run without FFmpeg.</summary>
		internal Action<FileEntry, CancellationToken, Action<double>?> ExtractFingerprintForPartialPass =
			(entry, ct, onProgress) => ExtractAudioFingerprint(entry, ct, onProgress);

		/// <summary>
		/// Deferred audio fingerprinting, at the start of the audio partial-clip pass. A
		/// fingerprint decodes the whole file, yet at that point the visual pass has already
		/// grouped the full duplicates, and of every group only the member that stands in as a
		/// partial-clip source needs one (<see cref="SelectPartialCandidates"/>). Its copies are
		/// not read at all. When that member turns out to have no usable audio, the next member
		/// of the group is fingerprinted instead.
		/// Runs per drive with the gather pass's concurrency caps, honors pause and Stop, leaves
		/// crash-journal breadcrumbs, checkpoints through the progress reports, and saves the
		/// database at the end, also after a Stop: the compare's abort path does not save, and
		/// this work can take hours on a large library.
		/// </summary>
		void FingerprintPartialCandidates() {
			bool retry = Settings.AlwaysRetryFailedSampling;
			var attempted = new HashSet<FileEntry>(ReferenceEqualityComparer.Instance);
			int extracted = 0;
			string label = T("Scan.Stage.AudioFingerprint");
			try {
				while (!cancelationTokenSource.IsCancellationRequested) {
					var (candidates, _) = SelectPartialCandidates(DatabaseUtils.Database
						.Where(e => !e.invalid && !e.IsImage &&
							(HasUsableAudioFingerprint(e) || NeedsAudioFingerprint(e, true, retry))),
						preferred: HasUsableAudioFingerprint);
					var todo = candidates
						.Where(e => !attempted.Contains(e) && NeedsAudioFingerprint(e, true, retry) && File.Exists(e.Path))
						.ToList();
					if (todo.Count == 0)
						break;
					foreach (FileEntry e in todo)
						attempted.Add(e);

					Logger.Instance.Info($"Partial clip detection: extracting {todo.Count:N0} audio fingerprint(s)...");
					InitProgress(todo.Count, label);
					RunPerDrive(todo, "Audio fingerprints", i => {
						if (!pauseTokenSource.TryWaitWhilePaused(cancelationTokenSource.Token))
							return;
						FileEntry entry = todo[i];
						string path = entry.Path;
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
							IncrementProgress(Path.GetFileName(path));
						}
					});
				}
			}
			finally {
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
			Logger.Instance.Info($"Partial clip detection: {extracted:N0} audio fingerprint(s) extracted" +
				(groupedSkipped > 0
					? $"; {groupedSkipped:N0} full duplicate(s) skipped, another member of their group stands in. A later compare-only run uses cached fingerprints only."
					: "."));
		}

		/// <summary>Grouped videos still without a fingerprint: the copies the deferred pass did not need to read.</summary>
		int CountGroupedWithoutFingerprint(bool retry) {
			var grouped = new HashSet<string>(Duplicates.Select(d => d.Path),
				CoreUtils.IsWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
			return DatabaseUtils.Database.Count(e => !e.invalid && !e.IsImage &&
				grouped.Contains(e.Path) && NeedsAudioFingerprint(e, true, retry));
		}

		/// <summary>
		/// Runs <paramref name="process"/> for every index of <paramref name="entries"/> with the
		/// gather pass's per-drive concurrency (#857): passes that read whole files off disk must
		/// not pile every worker onto one spinning disk or network share. A maximum parallelism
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
