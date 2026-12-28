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

using VDF.Core;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.Web.Services {
	public enum ScanState { Idle, Scanning, Comparing, Done, Aborted, Error }

	/// <summary>Outcome of a batch file operation (delete / move / link).</summary>
	public sealed class FileOpResult {
		public int Done;
		/// <summary>Files that are still where they were.</summary>
		public int Failed;
		/// <summary>Files that were not on disk to begin with; only their entries were removed.</summary>
		public int Missing;
		public long FreedBytes;
		public List<string> Errors { get; } = new();
	}

	public class ScanProgressArgs {
		public string CurrentFile { get; init; } = string.Empty;
		public int Current { get; init; }
		public int Max { get; init; }
		public TimeSpan Elapsed { get; init; }
		public TimeSpan Remaining { get; init; }
		public string CurrentStage { get; init; } = string.Empty;
		public int StageCurrent { get; init; }
		public int StageMax { get; init; }
	}

	/// <summary>
	/// Singleton service that owns the ScanEngine instance and exposes
	/// scan lifecycle operations to Blazor components via events and state.
	/// </summary>
	public sealed class ScanService : IDisposable {
		readonly ScanEngine _engine = new();
		readonly WebSettingsService _settingsService;
		CancellationTokenSource _cts = new();
		readonly object _startStopLock = new();
		bool _engineStarted;
		bool _maintainingDatabase;
		/// <summary>Tests swap the download.</summary>
		internal Func<CancellationToken, Task> DownloadAiComponents = token => VDF.Core.AI.AiComponents.DownloadAsync(null, token);

		public ScanState State { get; private set; } = ScanState.Idle;
		/// <summary>Stop was asked for, but the scan has not ended yet.</summary>
		public bool Stopping { get; private set; }
		public string? ErrorMessage { get; private set; }
		public ScanProgressArgs? LastProgress { get; private set; }
		/// <summary>Total files hashed (captured when BuildingHashesDone fires).</summary>
		public int FilesHashed { get; private set; }
		public IReadOnlyCollection<DuplicateItem> Duplicates => _engine.Duplicates;
		public Settings Settings => _engine.Settings;
		/// <summary>Test seam: lets tests seed results without driving a real scan.</summary>
		internal ScanEngine Engine => _engine;

		/// <summary>Caches for the thumbnail endpoints — cleared whenever the results change wholesale.</summary>
		public System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> HqThumbCache { get; } = new();
		public System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> FullThumbCache { get; } = new();

		void ClearThumbnailCaches() {
			HqThumbCache.Clear();
			FullThumbCache.Clear();
		}

		public event Action? StateChanged;

		public ScanService(WebSettingsService settingsService) {
			_settingsService = settingsService;
			settingsService.Load(_engine.Settings);

			_engine.FilesEnumerated += (_, _) => Notify();
			_engine.BuildingHashesDone += (_, _) => {
				FilesHashed = LastProgress?.Max ?? 0;
				LastProgress = null;
				State = ScanState.Comparing;
				Notify();
			};
			_engine.Progress += (_, e) => {
				LastProgress = new ScanProgressArgs {
					CurrentFile = e.CurrentFile,
					Current = e.CurrentPosition,
					Max = e.MaxPosition,
					Elapsed = e.Elapsed,
					Remaining = e.Remaining,
					CurrentStage = e.CurrentStage ?? string.Empty,
					StageCurrent = e.StageCurrent,
					StageMax = e.StageMax,
				};
				Notify();
			};
			// Skip low-res thumbnail retrieval — WebUI loads HQ thumbnails on demand
			// via the /thumbnail/hq endpoint. This makes results available immediately.
			_engine.ScanDone += (_, _) => EndScan(ScanState.Done);
			_engine.ScanAborted += (_, _) => {
				ErrorMessage = _engine.AbortReason;
				EndScan(ErrorMessage == null ? ScanState.Aborted : ScanState.Error);
			};
		}

		void EndScan(ScanState result) {
			lock (_startStopLock) {
				_engineStarted = false;
				Stopping = false;
				LastProgress = null;
				State = result;
			}
			Notify();
		}

		public async Task StartScanAndCompare() {
			lock (_startStopLock) {
				if (State == ScanState.Scanning || State == ScanState.Comparing) return;
				if (!_maintainingDatabase && !FileOpRunning) {
					_cts = new CancellationTokenSource();
					State = ScanState.Scanning;
				}
			}
			if (State != ScanState.Scanning) {
				SetError(new InvalidOperationException("A file operation or a database cleanup is running. Start the scan when it is done."));
				return;
			}
			ErrorMessage = null;
			LastProgress = null;
			FilesHashed = 0;
			_engine.Duplicates.Clear();
			ClearThumbnailCaches();
			Notify();
			try {
				CoreUtils.ThrowIfDatabaseFolderMissing(_engine.Settings.CustomDatabaseFolder);
				// Headless first-use AI component download, like the CLI — PrepareSearch
				// fails fast on missing components otherwise. Must be awaited, never
				// blocked on: this runs on the Blazor circuit's synchronization context,
				// and a sync-over-async wait deadlocks the whole circuit (the download's
				// continuations queue behind the blocked handler forever).
				if (_engine.Settings.NeedsAiComponents &&
					!VDF.Core.AI.AiComponents.IsReady) {
					VDF.Core.Utils.Logger.Instance.Info("Downloading AI components (ONNX Runtime + model, ~140 MB)...");
					await DownloadAiComponents(_cts.Token);
				}
				lock (_startStopLock) {
					_cts.Token.ThrowIfCancellationRequested();
					_engineStarted = true;
					_engine.StartSearch();
				}
			}
			catch (OperationCanceledException) when (_cts.IsCancellationRequested) {
				EndScan(ScanState.Aborted); // stopped during the download
				return;
			}
			catch (Exception ex) {
				SetError(ex);
				return;
			}
			Notify();
		}

		/// <summary>Called from global exception handlers to surface post-await async void exceptions.</summary>
		public void SetError(Exception ex) {
			ErrorMessage = ex.Message;
			EndScan(ScanState.Error);
		}

		public void Pause() => _engine.Pause();
		public void Resume() => _engine.Resume();

		/// <summary>Asks the scan to stop. <see cref="State"/> changes once it has ended and saved its work.</summary>
		public void Stop() {
			lock (_startStopLock) {
				if (State != ScanState.Scanning && State != ScanState.Comparing) return;
				Stopping = true;
				_cts.Cancel();
				if (_engineStarted)
					_engine.Stop();
			}
			Notify();
		}

		public bool SaveSettings() => _settingsService.Save(_engine.Settings);

		public void Reset() {
			if (State == ScanState.Scanning || State == ScanState.Comparing) return;
			State = ScanState.Idle;
			ErrorMessage = null;
			LastProgress = null;
			FilesHashed = 0;
			_engine.Duplicates.Clear();
			ClearThumbnailCaches();
			// Keep IncludeList/BlackList — resetting scan results should not
			// throw away the paths the user configured.
			Notify();
		}

		/// <summary>Removes items from the results list without touching the files on disk.</summary>
		public void RemoveFromResults(IEnumerable<DuplicateItem> items) {
			foreach (var item in items.ToList())
				_engine.Duplicates.Remove(item);
			DropSingletonGroups();
			Notify();
		}

		/// <summary>Drops groups that have shrunk to a single item — a group of one is not a duplicate.</summary>
		void DropSingletonGroups() {
			var keep = _engine.Duplicates
				.GroupBy(d => d.GroupId)
				.Where(g => g.Count() > 1)
				.Select(g => g.Key)
				.ToHashSet();
			foreach (var d in _engine.Duplicates.ToList())
				if (!keep.Contains(d.GroupId))
					_engine.Duplicates.Remove(d);
		}

		// === Batch file operations (delete / move / link) ===

		/// <summary>True while a delete/move/link batch is running.</summary>
		public bool FileOpRunning { get; private set; }
		public string FileOpVerb { get; private set; } = string.Empty;
		public int FileOpCurrent { get; private set; }
		public int FileOpMax { get; private set; }

		bool TryBeginFileOp(string verb, int max, FileOpResult result) {
			if (max == 0) return false;
			lock (_startStopLock) {
				if (FileOpRunning || _maintainingDatabase) {
					result.Failed = max;
					result.Errors.Add("another file operation or a database cleanup is running. Try again when it is done");
					return false;
				}
				FileOpRunning = true;
			}
			FileOpVerb = verb;
			FileOpCurrent = 0;
			FileOpMax = max;
			Notify();
			return true;
		}

		void EndFileOp() {
			FileOpRunning = false;
			FileOpVerb = string.Empty;
			Notify();
		}

		/// <summary>
		/// Deletes files from disk and removes them from results and the scan database. A file stays when the trash
		/// does not take it, and when none of the unselected files of its group is another copy.
		/// </summary>
		public Task<FileOpResult> DeleteItemsAsync(IEnumerable<DuplicateItem> items, bool permanent) =>
			RunDiskOperationAsync(items, permanent ? DiskDeletion.Mode.Permanently : DiskDeletion.Mode.Trash,
				permanent ? "Deleting" : "Moving to trash");

		/// <summary>
		/// Replaces each selected file with a hardlink or symlink to the kept file of its
		/// group (the highest-similarity unselected member that still exists on disk).
		/// </summary>
		public Task<FileOpResult> CreateLinksAsync(IEnumerable<DuplicateItem> items, bool hardLinks) =>
			RunDiskOperationAsync(items, hardLinks ? DiskDeletion.Mode.HardLink : DiskDeletion.Mode.SymbolicLink,
				hardLinks ? "Creating hardlinks" : "Creating symlinks");

		async Task<FileOpResult> RunDiskOperationAsync(IEnumerable<DuplicateItem> items, DiskDeletion.Mode mode, string verb) {
			var list = items.ToList();
			var result = new FileOpResult();
			if (!TryBeginFileOp(verb, list.Count, result))
				return result;
			try {
				await Task.Run(() => {
					var selected = list.ToHashSet();
					var keptPaths = _engine.Duplicates
						.Where(d => !selected.Contains(d))
						.GroupBy(d => d.GroupId)
						.ToDictionary(g => g.Key, g => g.OrderByDescending(d => d.Similarity).Select(d => d.Path).ToList());

					int withoutTrash = 0, lastCopies = 0;
					var sw = System.Diagnostics.Stopwatch.StartNew();
					DiskDeletion.Run(list, mode, d => d.Path, d => keptPaths.GetValueOrDefault(d.GroupId) ?? [], (item, outcome) => {
						switch (outcome.Outcome) {
						case DiskDeletion.Outcome.Deleted:
							result.Done++;
							result.FreedBytes += Math.Max(0, item.SizeLong);
							if (outcome.Message != null)
								result.Errors.Add($"{Path.GetFileName(item.Path)}: {outcome.Message}");
							RemoveEntry(item);
							break;
						case DiskDeletion.Outcome.Missing:
							// Already gone, so only the entry and the database record are removed.
							result.Missing++;
							RemoveEntry(item);
							break;
						case DiskDeletion.Outcome.NoTrash:
							withoutTrash++;
							break;
						case DiskDeletion.Outcome.LastCopy:
							lastCopies++;
							break;
						default:
							result.Failed++;
							result.Errors.Add($"{Path.GetFileName(item.Path)}: {outcome.Message}");
							break;
						}
						FileOpCurrent++;
						if (sw.ElapsedMilliseconds >= 100) { sw.Restart(); Notify(); }
					});

					result.Failed += withoutTrash + lastCopies;
					if (withoutTrash > 0)
						result.Errors.Insert(0, $"{withoutTrash} file(s) cannot be moved to the trash and are still there. Use \"Delete permanently\" for them");
					if (lastCopies > 0)
						result.Errors.Insert(0, $"{lastCopies} file(s) are still there because no other copy was found: the unselected files of the group are missing, on a drive that is not connected, or the same file under another path" +
							(mode is DiskDeletion.Mode.Trash or DiskDeletion.Mode.Permanently ? ". Select the whole group to delete it anyway" : string.Empty));
					if (result.Done + result.Missing > 0)
						ScanEngine.SaveDatabase();
					DropSingletonGroups();
				});
			}
			finally { EndFileOp(); }
			return result;

			void RemoveEntry(DuplicateItem item) {
				_engine.Duplicates.Remove(item);
				// Path-only entry — FileEntry(string) stats the file and throws once it's gone.
				ScanEngine.RemoveFromDatabase(new FileEntry { Path = item.Path });
			}
		}

		/// <summary>Moves files to a destination folder and updates the scan database paths.</summary>
		public async Task<FileOpResult> MoveItemsAsync(IEnumerable<DuplicateItem> items, string destinationFolder) {
			var list = items.ToList();
			var result = new FileOpResult();
			try { Directory.CreateDirectory(destinationFolder); }
			catch (Exception ex) {
				result.Errors.Add($"Cannot create destination folder: {ex.Message}");
				return result;
			}
			if (!TryBeginFileOp("Moving", list.Count, result))
				return result;
			try {
				await Task.Run(() => {
					var sw = System.Diagnostics.Stopwatch.StartNew();
					foreach (var item in list) {
						try {
							string dest = Path.Combine(destinationFolder, Path.GetFileName(item.Path));
							// Avoid overwriting existing files at destination
							int n = 1;
							string ext = Path.GetExtension(dest);
							string nameNoExt = Path.GetFileNameWithoutExtension(dest);
							while (File.Exists(dest))
								dest = Path.Combine(destinationFolder, $"{nameNoExt}_{n++}{ext}");
							File.Move(item.Path, dest);
							if (ScanEngine.GetFromDatabase(item.Path, out var dbEntry) && dbEntry != null)
								ScanEngine.UpdateFilePathInDatabase(dest, dbEntry);
							_engine.Duplicates.Remove(item);
							result.Done++;
						}
						catch (Exception ex) {
							result.Errors.Add($"{Path.GetFileName(item.Path)}: {ex.Message}");
							result.Failed++;
						}
						finally {
							FileOpCurrent++;
							if (sw.ElapsedMilliseconds >= 100) { sw.Restart(); Notify(); }
						}
					}
					if (result.Done > 0)
						ScanEngine.SaveDatabase();
					DropSingletonGroups();
				});
			}
			finally { EndFileOp(); }
			return result;
		}

		/// <summary>Removes database entries for files that no longer exist or have errors.</summary>
		/// <returns>How many entries were removed and how many stayed because their drive is not connected.</returns>
		public Task<(int Removed, int Offline)> CleanDatabaseAsync() => MaintainDatabaseAsync(_engine.CleanupDatabase);

		/// <summary>Wipes all entries from the scan database.</summary>
		public async Task ClearDatabaseAsync() {
			await MaintainDatabaseAsync(() => {
				ScanEngine.ClearDatabase();
				return Task.FromResult(true);
			});
			_engine.Duplicates.Clear();
			Notify();
		}

		/// <summary>
		/// Loads the database of the folder in the settings, which is not in memory before the first scan, and
		/// works on it. Never during a scan, which has its own unsaved work in that memory.
		/// </summary>
		async Task<T> MaintainDatabaseAsync<T>(Func<Task<T>> work) {
			lock (_startStopLock) {
				if (_maintainingDatabase || FileOpRunning || State is ScanState.Scanning or ScanState.Comparing)
					throw new InvalidOperationException("The database is in use. Try again when the scan or the file operation is done.");
				_maintainingDatabase = true;
			}
			try {
				CoreUtils.ThrowIfDatabaseFolderMissing(Settings.CustomDatabaseFolder);
				if (!await ScanEngine.LoadDatabase(Settings.CustomDatabaseFolder))
					throw new InvalidDataException(DatabaseUtils.LoadProblem);
				return await work();
			}
			finally {
				lock (_startStopLock)
					_maintainingDatabase = false;
			}
		}

		/// <summary>Number of file entries currently stored in the scan database.</summary>
		public int DatabaseEntryCount => VDF.Core.Utils.DatabaseUtils.Database.Count;

		/// <summary>
		/// Runs the single-pair detection diagnostic with the current settings and
		/// returns the step-by-step report. See <see cref="ScanEngine.TestFilePairAsync"/>.
		/// </summary>
		public Task<string> TestFilePairAsync(string fileA, string fileB) {
			if (State == ScanState.Scanning || State == ScanState.Comparing)
				return Task.FromResult("A scan is currently running. Wait for it to finish before running the file pair test.");
			return _engine.TestFilePairAsync(fileA, fileB);
		}

		void Notify() => StateChanged?.Invoke();

		public void Dispose() => _cts.Dispose();
	}
}
