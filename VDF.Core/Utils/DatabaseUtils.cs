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

using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using MemoryPack;

namespace VDF.Core.Utils {
	static class DatabaseUtils {
		static DatabaseUtils() => MemoryPackRegistration.Register();

		// Database on-disk formats, newest first:
		//   "VDFDB002" – streaming MemoryPack: header ints followed by one
		//               length-prefixed FileEntry payload at a time (see
		//               SerializeDatabaseStreaming). Bounds peak memory so saving a
		//               multi-million-entry library no longer OOM-kills the process
		//               mid-save (#814). Read by DatabaseFileReader.
		//   "VDFDB001" – whole-graph MemoryPack payload (still read for existing DBs).
		//   no magic  – protobuf-net database from 3.x / early 4.x, decoded by
		//               LegacyDatabaseReader.
		// Any older format is migrated to the newest on the next save.
		static ReadOnlySpan<byte> FormatMagic => "VDFDB001"u8;
		static ReadOnlySpan<byte> FormatMagicStreaming => "VDFDB002"u8;
		/// <summary>Magic, Version and ImageHashPipeline.</summary>
		const int HeaderSize = 8 + 2 * sizeof(int);

		internal static HashSet<FileEntry> Database => DbWrapper.Entries;
		internal static int DbVersion => DbWrapper.Version;
		static DatabaseWrapper DbWrapper = new();
		internal static string? CustomDatabaseFolder;
		static string? _resolvedDatabaseFolder;
		/// <summary>The folder the entries in memory were read from or saved to.</summary>
		static string? loadedFolder;

		static string ResolveDatabaseFolder() => CoreUtils.ResolveDatabaseFolder(CustomDatabaseFolder);

		internal static void InvalidateDatabaseFolder() => _resolvedDatabaseFolder = null;

		static string DatabaseFolder => _resolvedDatabaseFolder ??= ResolveDatabaseFolder();

		/// <summary>Resolved folder the database (and its sidecar files) live in.</summary>
		internal static string GetDatabaseFolderPath() => DatabaseFolder;

		/// <summary>True when the entries in memory are those of the database in <paramref name="customFolder"/>.</summary>
		internal static bool IsLoaded(string? customFolder) => IsInMemory(CoreUtils.ResolveDatabaseFolder(customFolder));

		static bool IsInMemory(string folder) => loadedFolder != null && IsSameFolder(loadedFolder, folder);

		/// <summary>True when this folder has a database, also when a crash kept it from getting its name.</summary>
		internal static bool Exists(string folder) =>
			File.Exists(FileUtils.SafePathCombine(folder, DatabaseName)) || File.Exists(FileUtils.SafePathCombine(folder, TempDatabaseName));

		static bool IsSameFolder(string folder, string otherFolder) =>
			Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)).Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(otherFolder)),
				CoreUtils.IsWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

		const string DatabaseName = "ScannedFiles.db", TempDatabaseName = "ScannedFiles_new.db";
		static string CurrentDatabasePath => FileUtils.SafePathCombine(DatabaseFolder, DatabaseName);
		/// <summary>The next database while it is written. A crash can leave it behind, complete or not.</summary>
		static string TempDatabasePath => FileUtils.SafePathCombine(DatabaseFolder, TempDatabaseName);
		/// <summary>The database as it was before the last save. It fills the gaps when the current one is damaged.</summary>
		static string BackupDatabasePath => FileUtils.SafePathCombine(DatabaseFolder, "ScannedFiles_backup.db");
		static string DamagedDatabasePath => FileUtils.SafePathCombine(DatabaseFolder, "ScannedFiles._DAMAGED.db");
		/// <summary>The current database is damaged, so the next save must not make it the backup.</summary>
		static bool currentIsDamaged;

		/// <summary>What the user should know about the last <see cref="LoadDatabase"/>: why it failed, or what it repaired.</summary>
		internal static string? LoadProblem { get; private set; }
		/// <summary>How long to wait for another program that has the database open.</summary>
		internal static TimeSpan LockedFileTimeout = TimeSpan.FromSeconds(10);

		/// <summary>
		/// Reads the database of the current folder. Damaged entries are left out, or taken from the backup.
		/// False when that is not possible. Then either nothing was changed, because the file cannot be opened,
		/// or it has no intact entry and was set aside for a new one, which <see cref="IsLoaded"/> tells.
		/// </summary>
		internal static bool LoadDatabase() {
			LoadProblem = null;
			try {
				return WaitWhileInUse(ReadDatabase);
			}
			catch (Exception e) {
				LoadProblem = $"The database in '{DatabaseFolder}' could not be read, and nothing was changed: {e.Message}";
				Logger.Instance.Error(LoadProblem);
				if (loadedFolder != null) { // the entries in memory are still those of this folder
					CustomDatabaseFolder = loadedFolder;
					InvalidateDatabaseFolder();
				}
				return false;
			}
		}

		/// <summary>Tries again while another program has the file open, but not for longer than <see cref="LockedFileTimeout"/>.</summary>
		static T WaitWhileInUse<T>(Func<T> access) {
			var waited = Stopwatch.StartNew();
			while (true) {
				try {
					return access();
				}
				catch (Exception e) when (IsInUse(e) && waited.Elapsed < LockedFileTimeout) {
					Thread.Sleep(250);
				}
			}
		}

		/// <summary>Another program has the file open, or a second VDF has just renamed it.</summary>
		static bool IsInUse(Exception e) => e is FileNotFoundException || e is IOException && (OperatingSystem.IsWindows()
			? (e.HResult & 0xFFFF) is 32 or 33 // ERROR_SHARING_VIOLATION, ERROR_LOCK_VIOLATION
			: e.HResult is 11 or 35); // EWOULDBLOCK on Linux and macOS

		static bool ReadDatabase() {
			var st = Stopwatch.StartNew();
			// When the file of an interrupted save is complete, it is the newest state. Otherwise it only counts
			// if the current database is damaged as well.
			DatabaseWrapper? current = null, unfinished = ReadDatabaseFile(TempDatabasePath, out bool complete);
			bool finishSave = complete;
			if (!complete)
				current = ReadDatabaseFile(CurrentDatabasePath, out complete);
			// Each folder has its own library: without a database in this one it starts empty, instead of
			// receiving the entries of the folder that was used before.
			DatabaseWrapper inMemory = IsInMemory(DatabaseFolder) ? DbWrapper : new();
			DatabaseWrapper loaded = finishSave ? unfinished! : current ?? inMemory;
			bool damaged = !complete && (unfinished ?? current) != null;
			if (damaged)
				loaded = MergeIntactEntries(unfinished, current, ReadDatabaseFile(BackupDatabasePath, out _), inMemory);
			bool nothingLeft = damaged && loaded.Entries.Count == 0;
			currentIsDamaged = damaged && current != null;

			if (nothingLeft && currentIsDamaged) {
				if (new FileInfo(CurrentDatabasePath).Length == 0)
					File.Delete(CurrentDatabasePath);
				else {
					File.Move(CurrentDatabasePath, DamagedDatabasePath, true);
					LoadProblem = $"The database was damaged, and none of its entries could be read. It is now called '{DamagedDatabasePath}', and the next scan starts a new one.";
					Logger.Instance.Error(LoadProblem);
				}
				currentIsDamaged = false;
			}
			DbWrapper = loaded;
			loadedFolder = DatabaseFolder;
			MigrateImageHashesIfNeeded(DbWrapper);
			if (LoadProblem != null)
				return false;
			if (unfinished == null && current == null)
				return true;

			Logger.Instance.Info($"Previously scanned files imported. {Database.Count:N0} files in {st.Elapsed}");
			HealPoisonedFingerprintsIfNeeded();
			if (damaged && !nothingLeft) {
				LoadProblem = $"The database was damaged. {Database.Count:N0} entries were recovered. Files that are missing now are read again by the next scan." +
					(currentIsDamaged ? $" The damaged database is kept as '{DamagedDatabasePath}'." : string.Empty);
				Logger.Instance.Warn(LoadProblem);
			}
			try {
				if (damaged && !nothingLeft)
					SaveDatabase();
				else if (finishSave)
					ReplaceCurrentDatabase();
				else if (unfinished != null)
					File.Delete(TempDatabasePath);
			}
			catch (Exception e) {
				Logger.Instance.Warn($"The database was read, but its files could not be put in order: {e.Message}");
			}
			return true;
		}

		/// <summary>Reads one database file as far as it is intact. Null when there is none.</summary>
		static DatabaseWrapper? ReadDatabaseFile(string path, out bool complete) {
			complete = false;
			if (!File.Exists(path))
				return null;
			// Not while a second VDF is still writing it.
			FileShare share = path == TempDatabasePath ? FileShare.None : FileShare.Read | FileShare.Delete;
			using var file = new FileStream(path, FileMode.Open, FileAccess.Read, share, bufferSize: 1);
			Logger.Instance.Info($"Found previously scanned files, importing '{Path.GetFileName(path)}'...");
			var content = new DatabaseWrapper { Version = UnknownVersion };
			if (file.Length == 0)
				return content;

			var reader = new DatabaseFileReader(file);
			ReadOnlySpan<byte> header = reader.Peek(0, HeaderSize);
			bool intactStart = header.Length == HeaderSize && header.StartsWith(FormatMagicStreaming);
			if (intactStart) {
				content.Version = BinaryPrimitives.ReadInt32LittleEndian(header[FormatMagicStreaming.Length..]);
				content.ImageHashPipeline = BinaryPrimitives.ReadInt32LittleEndian(header[(FormatMagicStreaming.Length + sizeof(int))..]);
			}
			else {
				try {
					content = ReadOlderFormat(file);
					complete = true;
					return content;
				}
				catch (Exception e) {
					Logger.Instance.Warn($"'{path}' does not start like a database: {e.Message}");
				}
			}
			reader.ReadEntries(intactStart ? HeaderSize : 0, content.Entries);
			complete = intactStart && reader.DamagedPlaces == 0;
			if (!complete)
				Logger.Instance.Warn($"'{path}' is not complete or damaged in {reader.DamagedPlaces:N0} place(s). {content.Entries.Count:N0} of its entries are intact.");
			return content;
		}

		static DatabaseWrapper ReadOlderFormat(FileStream file) {
			file.Position = 0;
			Span<byte> magic = stackalloc byte[8];
			if (file.ReadAtLeast(magic, magic.Length, throwOnEndOfStream: false) == magic.Length && magic.SequenceEqual(FormatMagic)) {
				// A non-empty file that deserializes to null is corrupt, not empty (#814).
				return MemoryPackSerializer.DeserializeAsync<DatabaseWrapper>(file)
					.AsTask().GetAwaiter().GetResult()
					?? throw new InvalidDataException("Database payload deserialized to null.");
			}
			// Legacy protobuf-net database (3.x / early 4.x).
			file.Position = 0;
			byte[] raw = new byte[file.Length];
			file.ReadExactly(raw);
			DatabaseWrapper legacy = LegacyDatabaseReader.Read(raw);
			Logger.Instance.Info("Legacy database format detected — it will be stored in the new format on the next save.");
			return legacy;
		}

		/// <summary>The version of a file whose start is damaged.</summary>
		const int UnknownVersion = -1;

		/// <summary>One database from the intact entries of several. The first one that knows a file counts, so the newest comes first.</summary>
		static DatabaseWrapper MergeIntactEntries(params DatabaseWrapper?[] databases) {
			DatabaseWrapper header = databases.First(d => d is { Version: not UnknownVersion })!;
			var merged = new DatabaseWrapper { Version = header.Version, ImageHashPipeline = CurrentImageHashPipeline };
			foreach (DatabaseWrapper database in databases.OfType<DatabaseWrapper>()) {
				if (database.Version == UnknownVersion)
					database.ImageHashPipeline = header.ImageHashPipeline;
				MigrateImageHashesIfNeeded(database);
				merged.Entries.UnionWith(database.Entries);
			}
			return merged;
		}

		// Stopping a scan on builds before the Stop-cancellation fix (fa902d3) could leave entries
		// "poisoned": AudioFingerprintError set plus an empty fingerprint although the file itself is
		// fine, permanently blocking every retry gate. That state is byte-identical to a genuine
		// extraction failure, so the two cannot be told apart per entry — instead every flagged entry
		// gets exactly ONE automatic retry: the flag is cleared once per database (tracked by a sidecar
		// marker), the next scan re-extracts, and genuinely broken files simply fail and re-flag once.
		static string FingerprintHealMarkerPath => FileUtils.SafePathCombine(DatabaseFolder, "ScannedFiles.fpheal1");
		static bool pendingFingerprintHealMarker;

		static void HealPoisonedFingerprintsIfNeeded() {
			if (File.Exists(FingerprintHealMarkerPath))
				return;
			int healed = 0;
			foreach (FileEntry entry in DbWrapper.Entries) {
				if (!entry.Flags.Has(EntryFlags.AudioFingerprintError))
					continue;
				entry.Flags.Set(EntryFlags.AudioFingerprintError, false);
				// The poisoned signature is an empty-but-not-null fingerprint; reset it to
				// "not yet extracted" unless another flag legitimately explains the emptiness.
				if (entry.AudioFingerprint is { Length: 0 } &&
					!entry.Flags.Any(EntryFlags.NoAudioTrack | EntryFlags.SilentAudioTrack))
					entry.AudioFingerprint = null;
				healed++;
			}
			// The marker is written by SaveDatabase once the cleared flags are persisted; writing it
			// here would strand the on-disk database unhealed if the app exits without saving.
			pendingFingerprintHealMarker = true;
			if (healed > 0)
				Logger.Instance.Info($"Audio fingerprint repair: cleared the error flag on {healed:N0} entries (possibly poisoned by stopping a scan in an older version) — they will be retried on the next scan.");
		}

		/// <summary>
		/// One-time migration: image gray bytes/pHashes produced by the old ImageSharp
		/// pipeline are not comparable with the FFmpeg pipeline (different luma weights
		/// and resampler), so clear them and let the next scan recompute. Cheap — images
		/// re-hash at one decode per file. Videos are unaffected (always FFmpeg-hashed).
		/// </summary>
		internal const int CurrentImageHashPipeline = 1;
		static void MigrateImageHashesIfNeeded(DatabaseWrapper wrapper) {
			if (wrapper.ImageHashPipeline >= CurrentImageHashPipeline)
				return;
			int cleared = 0;
			foreach (FileEntry entry in wrapper.Entries) {
				if (!entry.IsImage)
					continue;
				if (entry.grayBytes.Count > 0 || entry.PHashes.Count > 0 || entry.Flags.Has(EntryFlags.TooDark)) {
					entry.grayBytes.Clear();
					entry.PHashes.Clear();
					entry.Flags.Set(EntryFlags.TooDark, false);
					cleared++;
				}
			}
			wrapper.ImageHashPipeline = CurrentImageHashPipeline;
			if (cleared > 0)
				Logger.Instance.Info($"Image hash migration: cleared cached hashes of {cleared:N0} image(s) — they will be re-hashed with the FFmpeg pipeline on the next scan.");
		}
		internal static void Create16x16Database() {
			DbWrapper.Version = 1;
			SaveDatabase();
		}
		/// <summary>
		/// Removes the entries of deleted files and of files that could not be read. What stays: entries on a
		/// drive that is not connected, because its files are most likely still there and scanning them again
		/// takes hours, and with <paramref name="preserveDeletedContentMemory"/> also deleted files that can still
		/// be compared, the memory that recognizes a re-download.
		/// </summary>
		/// <returns>How many entries were removed and how many stayed because their drive is not connected.</returns>
		internal static (int Removed, int Offline) CleanupDatabase(bool preserveDeletedContentMemory = false) {
			var st = Stopwatch.StartNew();
			var drives = new DriveCheck();
			int offline = 0;
			int removed = Database.RemoveWhere(entry => {
				if (entry.Flags.Any(EntryFlags.MetadataError | EntryFlags.ThumbnailError))
					return true;
				switch (drives.Look(entry.Path)) {
				case DriveCheck.State.Offline:
					offline++;
					return false;
				case DriveCheck.State.Deleted:
					return !preserveDeletedContentMemory || !entry.HasComparableData();
				default:
					return false;
				}
			});

			st.Stop();
			Logger.Instance.Info($"Database cleanup has finished in: {st.Elapsed}, {removed} entries have been removed" +
				(offline > 0 ? $", {offline} entries were kept because their drive is not connected" : string.Empty));
			SaveDatabase();
			return (removed, offline);
		}
		internal static void SaveDatabase() {
			// A database that could not be read must not be replaced by the entries of another folder, or by none.
			if (!IsInMemory(DatabaseFolder) && Exists(DatabaseFolder))
				throw new InvalidOperationException($"The database in '{DatabaseFolder}' was not saved, because the one that is there has not been read.");
			Logger.Instance.Info($"Save scanned files to disk ({Database.Count:N0} files).");

			try {
				WriteTempDatabase();
			}
			catch (IOException e) when (AtomicFile.IsDiskFull(e) && !currentIsDamaged && File.Exists(BackupDatabasePath)) {
				Logger.Instance.Warn("The disk is full, so the backup of the database is deleted to make room for the new one.");
				File.Delete(BackupDatabasePath);
				WriteTempDatabase();
			}
			ReplaceCurrentDatabase();
			loadedFolder = DatabaseFolder;

			if (pendingFingerprintHealMarker) {
				try {
					File.WriteAllText(FingerprintHealMarkerPath, "Fingerprint error flags were reset once after the Stop-poisoning fix. Delete this file to run the reset again on next load.");
					pendingFingerprintHealMarker = false;
				}
				catch (Exception) { }
			}
		}

		/// <summary>Writes the entries in memory to the disk. When it is too full for them, no part of them stays there.</summary>
		static void WriteTempDatabase() {
			try {
				using FileStream stream = WaitWhileInUse(() => new FileStream(TempDatabasePath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16));
				SerializeDatabaseStreaming(stream, DbWrapper);
				stream.Flush(flushToDisk: true); // or else a power cut can leave the file with its new name, but without its content
			}
			catch (IOException e) when (AtomicFile.IsDiskFull(e)) {
				File.Delete(TempDatabasePath);
				throw;
			}
		}

		/// <summary>The current database becomes the backup, and the one that was just written takes its place.</summary>
		static void ReplaceCurrentDatabase() {
			// If the program ends between the two moves, LoadDatabase finds the new one under its temporary name.
			try {
				if (File.Exists(CurrentDatabasePath))
					Move(CurrentDatabasePath, currentIsDamaged ? DamagedDatabasePath : BackupDatabasePath);
			}
			catch (Exception e) {
				Logger.Instance.Warn($"The previous database could not be kept as a backup: {e.Message}");
			}
			//Reason: https://github.com/0x90d/videoduplicatefinder/issues/247
			Move(TempDatabasePath, CurrentDatabasePath);
			currentIsDamaged = false;

			static void Move(string file, string name) => WaitWhileInUse(() => {
				File.Move(file, name, overwrite: true);
				return true;
			});
		}

		/// <summary>
		/// Writes the database one <see cref="FileEntry"/> at a time so peak memory stays
		/// at a single serialized entry regardless of how many entries there are. The old
		/// whole-graph <c>SerializeAsync(stream, wrapper)</c> buffered the entire payload
		/// (multiple GB for libraries past ~1M files) in memory on top of the live object
		/// graph, which got the process OOM-killed mid-save (#814).
		///
		/// Layout: magic | Version (int32 LE) | ImageHashPipeline (int32 LE) |
		///         repeated [ entryLength (int32 LE >= 0) | MemoryPack(FileEntry) | checksum (uint32 LE) ] |
		///         terminator (int32 LE == -1).
		/// The checksum is part of entryLength, so versions that do not know it read the file as before. It tells
		/// a damaged entry from an intact one; most damage would otherwise go unnoticed and falsify matches.
		/// </summary>
		static void SerializeDatabaseStreaming(Stream stream, DatabaseWrapper wrapper) {
			stream.Write(FormatMagicStreaming);
			Span<byte> intBuf = stackalloc byte[sizeof(int)];
			BinaryPrimitives.WriteInt32LittleEndian(intBuf, wrapper.Version);
			stream.Write(intBuf);
			BinaryPrimitives.WriteInt32LittleEndian(intBuf, wrapper.ImageHashPipeline);
			stream.Write(intBuf);

			// Snapshot the set: a checkpoint save runs while scan threads are still
			// populating per-entry hash dictionaries. The set itself is not structurally
			// modified during a scan, so ToArray is safe.
			var buffer = new ArrayBufferWriter<byte>(1 << 16);
			int skipped = 0;
			foreach (FileEntry entry in wrapper.Entries.ToArray()) {
				buffer.ResetWrittenCount();
				try {
					lock (entry)
						MemoryPackSerializer.Serialize(buffer, entry);
				}
				catch (Exception) {
					// A periodic checkpoint can catch an entry whose hash dictionary is
					// being mutated by a worker thread ("Collection was modified"). Skip it
					// for this snapshot — it stays in memory and lands in the next save. The
					// final end-of-scan save runs with no concurrency, so it never skips.
					skipped++;
					continue;
				}
				BinaryPrimitives.WriteInt32LittleEndian(intBuf, buffer.WrittenCount + DatabaseFileReader.ChecksumSize);
				stream.Write(intBuf);
				stream.Write(buffer.WrittenSpan);
				BinaryPrimitives.WriteUInt32LittleEndian(intBuf, DatabaseFileReader.Checksum(buffer.WrittenSpan));
				stream.Write(intBuf);
			}
			BinaryPrimitives.WriteInt32LittleEndian(intBuf, -1);
			stream.Write(intBuf);

			if (skipped > 0)
				Logger.Instance.Info($"Database checkpoint skipped {skipped:N0} entries still being hashed; they will be saved on the next checkpoint.");
		}

		internal static void ClearDatabase() {
			Database.Clear();
			SaveDatabase();
			DeleteBackups();
		}
		/// <summary>Deletes what is left of former entries in other files. Clearing the database promises to delete all data.</summary>
		internal static void DeleteBackups() {
			File.Delete(BackupDatabasePath);
			File.Delete(DamagedDatabasePath);
		}
		/// <summary>The database entry for <paramref name="path"/>, without touching the file (it may be gone).</summary>
		internal static FileEntry? FindByPath(string path) =>
			Database.TryGetValue(FileEntry.CreateLookupKey(path), out FileEntry? entry) ? entry : null;

		internal static void BlacklistFileEntry(string filePath) {
			// Path-only lookup: blacklisting a result whose file was already deleted used to
			// throw from FileEntry(string), which stats the file.
			FileEntry? actualValue = FindByPath(filePath);
			if (actualValue == null)
				return;
			actualValue.Flags.Set(EntryFlags.ManuallyExcluded);
		}
		internal static void UpdateFilePath(string newPath, FileEntry dbEntry) {
			Database.Remove(dbEntry);
			dbEntry.Path = newPath;
			Database.Add(dbEntry);
		}
		// Typed JsonTypeInfo overloads only: the generic overloads carry
		// RequiresUnreferencedCode/RequiresDynamicCode and pollute Native AOT publish
		// logs even though metadata is source-generated. WriteIndented is the only
		// caller-supplied option that matters here; everything else is fixed by the
		// contexts (IncludeFields, case-insensitive names).
		internal static bool ExportDatabaseToJson(string jsonFile, JsonSerializerOptions options) {
			try {
				// File.Create, not OpenWrite: overwriting a previously larger export with
				// OpenWrite leaves trailing garbage that breaks re-import.
				using var stream = File.Create(jsonFile);
				JsonSerializer.Serialize(stream, DbWrapper, options.WriteIndented
					? CoreJsonPrettyContext.Default.DatabaseWrapper
					: CoreJsonContext.Default.DatabaseWrapper);
				stream.Close();
			}
			catch (JsonException e) {
				Logger.Instance.Error($"Failed to serialize database to json because: {e}");
				return false;
			}
			catch (Exception e) {
				Logger.Instance.Error($"Failed to export database to json because: {e}");
				return false;
			}
			return true;
		}
		/// <summary>
		/// Writes a privacy-preserving graybytes dump for bug reports: the 32x32 grayscale
		/// hashes and pHashes VDF computed for every entry, but <b>no file paths or names</b>
		/// (entries are anonymized to a running id). Lets maintainers diagnose extraction bugs
		/// (e.g. degenerate/duplicate graybytes producing false matches) from the actual stored
		/// data without the user having to hand over their library's paths. Written with
		/// Utf8JsonWriter so it stays AOT/trim safe.
		/// </summary>
		internal static bool ExportGrayBytesDiagnostic(string jsonFile) {
			try {
				using var stream = File.Create(jsonFile);
				using var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false });
				w.WriteStartObject();
				w.WriteString("note", "Path-scrubbed VDF graybytes diagnostic. Contains NO file paths or names. " +
					"grayFrames are base64-encoded 32x32 grayscale buffers (1024 bytes each), ordered by sample position.");
				w.WriteNumber("entryCount", Database.Count);
				w.WriteStartArray("entries");
				int id = 0;
				foreach (FileEntry e in Database) {
					w.WriteStartObject();
					w.WriteNumber("id", id++);
					w.WriteBoolean("isImage", e.IsImage);
					var stream0 = e.mediaInfo?.Streams?.FirstOrDefault(s => s.Width > 0 && s.Height > 0);
					w.WriteNumber("width", stream0?.Width ?? 0);
					w.WriteNumber("height", stream0?.Height ?? 0);
					w.WriteNumber("durationSeconds", e.mediaInfo?.Duration.TotalSeconds ?? 0d);
					w.WriteBoolean("tooDark", e.IsTooDark);
					w.WriteBoolean("thumbnailError", e.HasThubmanilError);
					w.WriteStartArray("grayFrames");
					foreach (var kv in e.grayBytes.OrderBy(k => k.Key)) {
						if (kv.Value == null)
							w.WriteNullValue();
						else
							w.WriteBase64StringValue(kv.Value);
					}
					w.WriteEndArray();
					w.WriteStartArray("pHashes");
					foreach (var kv in e.PHashes.OrderBy(k => k.Key)) {
						if (kv.Value == null)
							w.WriteNullValue();
						else
							w.WriteNumberValue(kv.Value.Value);
					}
					w.WriteEndArray();
					w.WriteEndObject();
				}
				w.WriteEndArray();
				w.WriteEndObject();
				w.Flush();
				return true;
			}
			catch (Exception e) {
				Logger.Instance.Error($"Failed to export graybytes diagnostic: {e}");
				return false;
			}
		}

		internal static bool ImportDatabaseFromJson(string jsonFile, JsonSerializerOptions options) {
			try {
				using var stream = File.OpenRead(jsonFile);
				DbWrapper = JsonSerializer.Deserialize(stream, CoreJsonContext.Default.DatabaseWrapper)!;
				stream.Close();
			}
			catch (JsonException e) {
				Logger.Instance.Error($"Failed to deserialize database from json because: {e}");
				return false;
			}
			catch (Exception e) {
				Logger.Instance.Error($"Failed to import database from json because: {e}");
				return false;
			}
			return true;
		}
	}
}
