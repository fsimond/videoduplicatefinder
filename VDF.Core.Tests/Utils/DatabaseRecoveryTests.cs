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

using System.Buffers.Binary;
using System.Text;
using MemoryPack;
using VDF.Core.Utils;

namespace VDF.Core.Tests.Utils;

/// <summary>
/// The database takes hours to build. Damage on the disk, a crash, a full disk or a program that has the file
/// open must not cost more of it than the entries that were hit.
/// </summary>
[Collection("DatabaseUtils")] // the process-wide database
public sealed class DatabaseRecoveryTests : IDisposable {
	readonly string dir = Directory.CreateTempSubdirectory("vdf-recovery-").FullName;
	readonly string library, otherLibrary;
	readonly TimeSpan timeout = DatabaseUtils.LockedFileTimeout;

	public DatabaseRecoveryTests() {
		library = Directory.CreateDirectory(Path.Combine(dir, "library")).FullName;
		otherLibrary = Directory.CreateDirectory(Path.Combine(dir, "other")).FullName;
		DatabaseUtils.LockedFileTimeout = TimeSpan.Zero;
		ForgetEntries();
	}

	public void Dispose() {
		DatabaseUtils.LockedFileTimeout = timeout;
		UseFolder(null);
		DatabaseUtils.Database.Clear();
		Directory.Delete(dir, true);
	}

	string Current => Path.Combine(library, "ScannedFiles.db");
	string Unfinished => Path.Combine(library, "ScannedFiles_new.db");
	string Backup => Path.Combine(library, "ScannedFiles_backup.db");
	string Damaged => Path.Combine(library, "ScannedFiles._DAMAGED.db");

	static void UseFolder(string? folder) {
		DatabaseUtils.CustomDatabaseFolder = folder;
		DatabaseUtils.InvalidateDatabaseFolder();
	}

	/// <summary>Like a new start of the program: the entries of the library are not in memory.</summary>
	void ForgetEntries() {
		UseFolder(otherLibrary);
		Assert.True(DatabaseUtils.LoadDatabase());
		UseFolder(library);
	}

	static string Name(int i) => $"clip-{i:00}.mp4";

	/// <param name="version">Tells an older state of the entry from a newer one.</param>
	static FileEntry Entry(int i, int version = 1) {
		var frame = new byte[1024];
		new Random(i).NextBytes(frame);
		return new FileEntry {
			_Path = Name(i), Folder = "folder", FileSize = version, OsHash = $"{i:x16}",
			grayBytes = new() { [1.5] = frame }, PHashes = new() { [1.5] = (ulong)i, [3] = null },
			AudioFingerprint = Enumerable.Range(i, 50).Select(k => (uint)k).ToArray(),
			mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(i), Streams = [new() { CodecType = "video", Width = 640 }] },
		};
	}

	static void Save(IEnumerable<FileEntry> entries) {
		DatabaseUtils.Database.Clear();
		DatabaseUtils.Database.UnionWith(entries);
		DatabaseUtils.SaveDatabase();
	}
	static void Save(int count, int version = 1) => Save(Enumerable.Range(0, count).Select(i => Entry(i, version)));

	/// <summary>Reads the library like a new start of the program. No entry may differ from what was saved.</summary>
	int[] Load() {
		ForgetEntries();
		Assert.True(DatabaseUtils.LoadDatabase(), DatabaseUtils.LoadProblem);
		return Loaded();
	}

	static int[] Loaded() {
		foreach (FileEntry entry in DatabaseUtils.Database)
			Assert.Equal(Content(Entry(Number(entry), (int)entry.FileSize)), Content(entry));
		return DatabaseUtils.Database.Select(Number).Order().ToArray();
	}
	/// <summary>All fields as text. The stored bytes are no measure: MemoryPack also copies the unused ones of a ulong?.</summary>
	static string Content(FileEntry e) => string.Join('|', e._Path, e.Folder, e.FileSize, e.Flags, e.OsHash, e.mediaInfo!.Duration, e.mediaInfo.Streams![0].Width,
		string.Join(',', e.PHashes.OrderBy(h => h.Key)), string.Join(',', e.AudioFingerprint!), string.Join(',', e.grayBytes.Select(g => g.Key + Convert.ToHexString(g.Value!))));
	static int Number(FileEntry entry) => int.Parse(entry._Path[5..7]);
	static int[] AllExcept(int count, params int[] missing) => Enumerable.Range(0, count).Except(missing).ToArray();

	/// <summary>Where an entry begins, with its length in front.</summary>
	static int Start(byte[] file, int i) {
		int position = 16;
		while (file.AsSpan(position, sizeof(int) + BitConverter.ToInt32(file, position)).IndexOf(Encoding.UTF8.GetBytes(Name(i))) < 0)
			position += sizeof(int) + BitConverter.ToInt32(file, position);
		return position;
	}
	static int Middle(byte[] file, int i) => Start(file, i) + BitConverter.ToInt32(file, Start(file, i)) / 2;

	static byte[] Change(string path, Func<byte[], byte[]> change) {
		byte[] damaged = change(File.ReadAllBytes(path));
		File.WriteAllBytes(path, damaged);
		return damaged;
	}
	static byte[] Flip(byte[] file, int position) {
		file[position] ^= 1;
		return file;
	}
	static byte[] Clear(byte[] file, int from, int to) {
		Array.Clear(file, from, to - from);
		return file;
	}

	public static TheoryData<string, int[]> Damages => new() {
		{ "one byte of an entry", [7] },
		{ "its length", [7] },
		{ "its checksum", [7] },
		{ "a block", [7, 8, 9] },
		{ "a block that looks like the end mark", [7, 8] },
		{ "bytes that look like entries", [7] },
		{ "the end", [15, 16, 17, 18, 19] },
		{ "the end mark", [] },
		{ "the header", [] },
		{ "the start", [0, 1, 2, 3, 4, 5] },
	};
	static byte[] Damage(byte[] file, string what) => what switch {
		"one byte of an entry" => Flip(file, Middle(file, 7)),
		"its length" => Flip(file, Start(file, 7)),
		"its checksum" => Flip(file, Start(file, 8) - 1),
		"a block" => Clear(file, Middle(file, 7), Middle(file, 9)),
		"a block that looks like the end mark" => FillWithEndMarks(file, Start(file, 7), Middle(file, 8)),
		// One without members and too short for a checksum, and one with an empty member
		"bytes that look like entries" => Put(file, Middle(file, 7), [3, 0, 0, 0, 0, 2, 0, 0, 0, 1, 0]),
		"bytes that look like entries in a block" => Put(Damage(file, "a block"), Middle(file, 7), [3, 0, 0, 0, 0, 2, 0, 0, 0, 1, 0]),
		"the end" => file[..Middle(file, 15)],
		"the end mark" => file[..^4],
		"the header" => Clear(file, 0, 16),
		"the start" => Clear(file, 0, Middle(file, 5)),
		_ => throw new ArgumentException(what)
	};
	static byte[] Put(byte[] file, int position, byte[] bytes) {
		bytes.CopyTo(file, position);
		return file;
	}
	static byte[] FillWithEndMarks(byte[] file, int from, int to) {
		file.AsSpan(from, to - from).Fill(0xFF);
		return file;
	}

	[Theory]
	[MemberData(nameof(Damages))]
	public void Damage_CostsOnlyTheEntriesItHit(string what, int[] hit) {
		Save(20);
		byte[] damaged = Change(Current, file => Damage(file, what));

		Assert.Equal(AllExcept(20, hit), Load());
		Assert.Contains($"{20 - hit.Length} entries were recovered", DatabaseUtils.LoadProblem);
		Assert.Equal(damaged, File.ReadAllBytes(Damaged));
		// Repaired at once, so the next start has nothing to complain about.
		Assert.Equal(AllExcept(20, hit), Load());
		Assert.Null(DatabaseUtils.LoadProblem);
	}

	[Theory]
	[MemberData(nameof(Damages))]
	public void TheBackup_FillsTheGaps(string what, int[] hit) {
		Save(20, version: 1);
		Save(20, version: 2);
		byte[] backup = File.ReadAllBytes(Backup);
		Change(Current, file => Damage(file, what));

		Assert.Equal(AllExcept(20), Load());
		Assert.Equal(hit, DatabaseUtils.Database.Where(e => e.FileSize == 1).Select(Number).Order()); // only those are the older ones
		Assert.Equal(backup, File.ReadAllBytes(Backup)); // the damaged database did not become the backup
	}

	[Fact]
	public void DamageInBothFiles_IsNoLoss_WhenItHitDifferentEntries() {
		Save(20);
		Save(20);
		Change(Current, file => Damage(file, "one byte of an entry"));
		Change(Backup, file => Flip(file, Middle(file, 12)));

		Assert.Equal(AllExcept(20), Load());
	}

	[Fact]
	public void EntriesInMemory_FillTheGapsToo() {
		Save(20);
		Change(Current, file => Damage(file, "one byte of an entry"));

		Assert.True(DatabaseUtils.LoadDatabase()); // like every scan does while the program runs

		Assert.Equal(AllExcept(20), Loaded());
	}

	static void SavePictures() => Save(Enumerable.Range(0, 5).Select(i => {
		FileEntry entry = Entry(i);
		entry.Flags.Set(EntryFlags.IsImage);
		return entry;
	}));

	// Only the start of a file says how its pictures were hashed.
	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void WithADamagedStart_PicturesKeepTheirHashes_IfTheBackupKnowsHowTheyWereMade(bool hasBackup) {
		SavePictures();
		if (hasBackup)
			SavePictures();
		Change(Current, file => Damage(file, "the header"));

		ForgetEntries();
		Assert.True(DatabaseUtils.LoadDatabase());

		Assert.Equal(Enumerable.Repeat(hasBackup ? 1 : 0, 5), DatabaseUtils.Database.Select(e => e.grayBytes.Count));
	}

	// The pictures in an older backup can be hashed in another way, so their hashes must not be mixed with new ones.
	[Fact]
	public void PicturesFromABackupWithOtherHashes_AreHashedAgain() {
		SavePictures();
		SavePictures();
		Change(Current, file => Flip(file, Middle(file, 3)));
		Change(Backup, file => Clear(file, 12, 16)); // ImageHashPipeline 0

		ForgetEntries();
		Assert.True(DatabaseUtils.LoadDatabase());

		Assert.Equal([1, 1, 1, 0, 1], DatabaseUtils.Database.OrderBy(Number).Select(e => e.grayBytes.Count));
	}

	// Without the right start, the file is first taken for one of the older formats.
	[Fact]
	public void AnyChangedBitInTheStart_CostsNothing() {
		Save(5);
		byte[] intact = File.ReadAllBytes(Current);
		for (int bit = 0; bit < 64; bit++) {
			byte[] file = [.. intact];
			file[bit / 8] ^= (byte)(1 << bit % 8);
			File.WriteAllBytes(Current, file);
			Assert.Equal(AllExcept(5), Load());
		}
	}

	/// <summary>What versions without checksums write.</summary>
	static byte[] WithoutChecksums(byte[] file) {
		var older = new MemoryStream();
		older.Write(file, 0, 16);
		int position = 16;
		while (BitConverter.ToInt32(file, position) is var length and >= 0) {
			older.Write(BitConverter.GetBytes(length - 4));
			older.Write(file, position + 4, length - 4);
			position += 4 + length;
		}
		older.Write(BitConverter.GetBytes(-1));
		return older.ToArray();
	}

	[Fact]
	public void FilesOfOlderVersions_HaveNoChecksums_AndAreReadAsBefore() {
		Save(20);
		Change(Current, WithoutChecksums);

		Assert.Equal(AllExcept(20), Load());
		Assert.Null(DatabaseUtils.LoadProblem);
	}

	[Theory]
	[InlineData("its length", new[] { 7 })]
	[InlineData("a block", new[] { 7, 8, 9 })]
	[InlineData("bytes that look like entries in a block", new[] { 7, 8, 9 })]
	[InlineData("the end", new[] { 15, 16, 17, 18, 19 })]
	[InlineData("the header", new int[0])]
	public void DamageInFilesOfOlderVersions_AlsoCostsOnlyTheEntriesItHit(string what, int[] hit) {
		Save(20);
		Change(Current, file => Damage(WithoutChecksums(file), what));

		Assert.Equal(AllExcept(20, hit), Load());
	}

	// There, a changed byte is only noticed when the entry cannot be read any more.
	[Fact]
	public void AnyChangedByteInFilesOfOlderVersions_CostsAtMostItsEntry() {
		Save(5);
		byte[] intact = WithoutChecksums(File.ReadAllBytes(Current));
		int start = Start(intact, 2), end = Start(intact, 3);
		for (int position = start; position < end; position += 7) {
			byte[] file = [.. intact];
			file[position] ^= 0xFF;
			File.WriteAllBytes(Current, file);
			ForgetEntries();
			Assert.True(DatabaseUtils.LoadDatabase(), DatabaseUtils.LoadProblem);
			Assert.Superset(new HashSet<string> { Name(0), Name(1), Name(3), Name(4) }, DatabaseUtils.Database.Select(e => e._Path).ToHashSet());
		}
	}

	// The loop of the versions before the checksum. They have to get along with a database that a newer one saved.
	[Fact]
	public void OlderVersions_ReadTheNewFiles() {
		Save(20);
		using var stream = File.OpenRead(Current);
		using var reader = new BinaryReader(stream);
		Assert.Equal("VDFDB002"u8.ToArray(), reader.ReadBytes(8));
		Assert.Equal([3, 1], new[] { reader.ReadInt32(), reader.ReadInt32() });

		var entries = new List<FileEntry>();
		while (reader.ReadInt32() is var length and not -1)
			entries.Add(MemoryPackSerializer.Deserialize<FileEntry>(reader.ReadBytes(length))!);

		Assert.Equal(stream.Length, stream.Position);
		Assert.Equal(Enumerable.Range(0, 20).Select(i => Content(Entry(i))), entries.OrderBy(Number).Select(Content));
	}

	// The reader checks the lengths in the header of an entry, which MemoryPack stores in one, three or five bytes.
	[Fact]
	public void EntriesOfAnyLength_AreIntact() {
		int[] lengths = [0, 1, 2, .. Enumerable.Range(25, 10), .. Enumerable.Range(8185, 10), 16_384, 300_000];
		DatabaseUtils.Database.Clear();
		foreach (int length in lengths)
			DatabaseUtils.Database.Add(new FileEntry { _Path = new string('a', 1 + length % 40_000), Folder = "", OsHash = new string('b', length % 300), AudioFingerprint = new uint[length] });
		Assert.Equal(lengths.Length, DatabaseUtils.Database.Count);
		DatabaseUtils.SaveDatabase();

		ForgetEntries();
		Assert.True(DatabaseUtils.LoadDatabase());

		Assert.Null(DatabaseUtils.LoadProblem);
		Assert.Equal(lengths, DatabaseUtils.Database.Select(e => e.AudioFingerprint!.Length).Order());
	}

	// A crash right after the file was created left it empty. The next start then began with an empty library, and
	// the next save replaced the good database with it.
	[Theory]
	[InlineData("")]
	[InlineData("VDFDB002")]
	[InlineData("half")]
	public void AnInterruptedSave_DoesNotHideTheDatabase(string unfinished) {
		Save(20);
		File.WriteAllBytes(Unfinished, unfinished == "half" ? File.ReadAllBytes(Current)[..5000] : Encoding.UTF8.GetBytes(unfinished));

		Assert.Equal(AllExcept(20), Load());
		Assert.Null(DatabaseUtils.LoadProblem);
		Assert.False(File.Exists(Unfinished));
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)] // the program ended between the two moves
	public void ASaveThatOnlyLacksItsName_IsFinished(bool currentExists) {
		Save(5, version: 1);
		byte[] older = File.ReadAllBytes(Current);
		Save(20, version: 2);
		File.Move(Current, Unfinished);
		File.Delete(Backup);
		File.WriteAllBytes(currentExists ? Current : Backup, older);
		byte[] newer = File.ReadAllBytes(Unfinished);
		Assert.True(DatabaseUtils.Exists(library));

		Assert.Equal(AllExcept(20), Load());

		Assert.All(DatabaseUtils.Database, e => Assert.Equal(2, e.FileSize));
		Assert.Equal(newer, File.ReadAllBytes(Current));
		Assert.Equal(older, File.ReadAllBytes(Backup));
		Assert.False(File.Exists(Unfinished));
	}

	[Fact]
	public void AnInterruptedSaveOfADamagedDatabase_LosesNothingEither() {
		Save(20, version: 1);
		Save(20, version: 2);
		byte[] file = File.ReadAllBytes(Current);
		File.WriteAllBytes(Unfinished, file[..Middle(file, 10)]); // 0 to 9
		Change(Current, f => Clear(f, 0, Middle(f, 15))); // 16 to 19

		Assert.Equal(AllExcept(20), Load());
		Assert.Equal([10, 11, 12, 13, 14, 15], DatabaseUtils.Database.Where(e => e.FileSize == 1).Select(Number).Order());
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void AnEmptyFile_IsReplacedByTheBackup(bool hasBackup) {
		Save(20);
		Save(20);
		File.WriteAllBytes(Current, []);
		if (!hasBackup)
			File.Delete(Backup);

		Assert.Equal(hasBackup ? AllExcept(20) : [], Load());
		Assert.Equal(hasBackup, DatabaseUtils.LoadProblem != null);
		Assert.Equal(hasBackup, File.Exists(Current));
	}

	[Fact]
	public void ADatabaseDeletedByHand_DoesNotComeBack() {
		Save(20);
		Save(20);
		File.Delete(Current);
		Assert.False(DatabaseUtils.Exists(library));

		Assert.Empty(Load());
		Assert.Null(DatabaseUtils.LoadProblem);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void WithoutAnyIntactEntry_TheFileIsSetAside_AndTheLibraryStartsEmpty(bool zeros) {
		byte[] content = zeros ? new byte[5000] : Encoding.UTF8.GetBytes("This is not a database.");
		File.WriteAllBytes(Current, content);
		ForgetEntries();

		Assert.False(DatabaseUtils.LoadDatabase());

		Assert.Contains("none of its entries could be read", DatabaseUtils.LoadProblem);
		Assert.True(DatabaseUtils.IsLoaded(library)); // a scan can go on and fill the new one
		Assert.Empty(DatabaseUtils.Database);
		Assert.False(File.Exists(Current));
		Assert.Equal(content, File.ReadAllBytes(Damaged));
		Assert.Empty(Load());
	}

	[Fact]
	public void ALockedDatabase_IsLeftAlone() {
		Save(20);
		byte[] before = File.ReadAllBytes(Current);
		ForgetEntries();
		using (new FileStream(Current, FileMode.Open, FileAccess.Read, FileShare.None)) {
			Assert.False(DatabaseUtils.LoadDatabase());
			Assert.Contains("nothing was changed", DatabaseUtils.LoadProblem);
			Assert.False(DatabaseUtils.IsLoaded(library));

			// The entries in memory still belong to the other folder.
			Assert.True(DatabaseUtils.IsLoaded(otherLibrary));
			DatabaseUtils.SaveDatabase();
			Assert.True(File.Exists(Path.Combine(otherLibrary, "ScannedFiles.db")));
		}
		Assert.Equal(before, File.ReadAllBytes(Current));
		Assert.Equal([Current], Directory.GetFiles(library));
		Assert.Equal(AllExcept(20), Load());
	}

	[Fact]
	public async Task ADatabaseThatIsLockedForAMoment_IsWaitedFor() {
		Save(20);
		ForgetEntries();
		DatabaseUtils.LockedFileTimeout = TimeSpan.FromSeconds(30);
		var locked = new FileStream(Current, FileMode.Open, FileAccess.Read, FileShare.None);
		Task<bool> loading = Task.Run(DatabaseUtils.LoadDatabase);
		await Task.Delay(300);
		Assert.False(loading.IsCompleted);
		locked.Dispose();

		Assert.True(await loading);
		Assert.Equal(AllExcept(20), Loaded());
	}

	// Backup and sync programs open the files they find. At the end of a scan, that cost its results.
	[Theory]
	[InlineData("ScannedFiles.db")]
	[InlineData("ScannedFiles_new.db")]
	public async Task AFileThatIsOpenElsewhereForAMoment_DoesNotStopTheSave(string name) {
		if (!OperatingSystem.IsWindows()) return; // elsewhere an open file can be replaced
		Save(5);
		DatabaseUtils.LockedFileTimeout = TimeSpan.FromSeconds(30);
		var open = new FileStream(Path.Combine(library, name), FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read);
		Task saving = Task.Run(() => Save(20));
		await Task.Delay(300);
		Assert.False(saving.IsCompleted);
		open.Dispose();

		await saving;
		Assert.True(File.Exists(Backup));
		Assert.Equal(AllExcept(20), Load());
	}

	// The scan went on without its database and replaced it with the files it had found itself.
	[Fact]
	public async Task AScanWithALockedDatabase_Stops_AndSaysWhy() {
		Save(20);
		byte[] before = File.ReadAllBytes(Current);
		ForgetEntries();
		DatabaseUtils.Database.Clear();
		var engine = new ScanEngine();
		engine.Settings.CustomDatabaseFolder = library;
		var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		engine.ScanAborted += (_, _) => ended.TrySetResult(false);
		engine.ScanDone += (_, _) => ended.TrySetResult(true);
		using (new FileStream(Current, FileMode.Open, FileAccess.Read, FileShare.None)) {
			engine.StartCompare(); // needs no FFmpeg

			Assert.False(await ended.Task.WaitAsync(TimeSpan.FromSeconds(30)));
			Assert.Contains(Current, engine.AbortReason);
		}
		Assert.Equal(before, File.ReadAllBytes(Current));

		ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
		engine.StartCompare();
		Assert.True(await ended.Task.WaitAsync(TimeSpan.FromSeconds(30)), engine.AbortReason);
		Assert.Null(engine.AbortReason);
		Assert.Equal(20, DatabaseUtils.Database.Count);
	}

	[Fact]
	public void SaveDatabase_NeverReplacesADatabaseThatWasNotRead() {
		Save(20);
		byte[] before = File.ReadAllBytes(Current);
		ForgetEntries();

		Assert.Throws<InvalidOperationException>(DatabaseUtils.SaveDatabase);

		Assert.Equal(before, File.ReadAllBytes(Current));
	}

	[Fact]
	public void EverySave_KeepsThePreviousDatabase() {
		Save(5, version: 1);
		byte[] first = File.ReadAllBytes(Current);
		Assert.False(File.Exists(Backup));
		Save(6, version: 2);
		byte[] second = File.ReadAllBytes(Current);
		Assert.Equal(first, File.ReadAllBytes(Backup));
		Save(7, version: 3);
		Assert.Equal(second, File.ReadAllBytes(Backup));
	}

	[Fact]
	public void ABackupThatIsOpenElsewhere_DoesNotStopTheSave() {
		if (!OperatingSystem.IsWindows()) return; // elsewhere an open file can be replaced
		Save(5);
		Save(6);
		using (new FileStream(Backup, FileMode.Open, FileAccess.Read, FileShare.Read))
			Save(20);

		Assert.Equal(AllExcept(20), Load());
	}

	// It promises to delete all stored data.
	[Fact]
	public void ClearDatabase_LeavesNoCopyBehind() {
		Save(20);
		Change(Current, file => Damage(file, "one byte of an entry"));
		Load();
		DatabaseUtils.SaveDatabase();
		Assert.True(File.Exists(Damaged) && File.Exists(Backup));

		DatabaseUtils.ClearDatabase();

		Assert.DoesNotContain(Directory.GetFiles(library), f => File.ReadAllBytes(f).AsSpan().IndexOf("clip-"u8) >= 0);
		Assert.Empty(Load());
	}

	[Fact]
	public void OnAFullDisk_TheBackupMakesRoomForTheNewDatabase() {
		if (!OperatingSystem.IsLinux()) return; // /dev/full accepts no byte, like a full disk
		Save(5);
		Save(6);
		Assert.True(File.Exists(Backup));
		File.CreateSymbolicLink(Unfinished, "/dev/full");

		Save(20);

		Assert.False(File.Exists(Unfinished));
		Assert.Equal(AllExcept(20), Load());

		// Without a backup there is nothing to give away. The current database has to stay as it is.
		File.Delete(Backup);
		File.CreateSymbolicLink(Unfinished, "/dev/full");
		Assert.True(AtomicFile.IsDiskFull(Assert.ThrowsAny<IOException>(() => Save(3))));
		Assert.False(File.Exists(Unfinished));
		Assert.Equal(AllExcept(20), Load());
	}

	/// <summary>A file on a disk with a place that cannot be read any more.</summary>
	sealed class FileWithABadPlace(byte[] content, int from, int to, int error) : MemoryStream(content) {
		public override int Read(Span<byte> buffer) =>
			Position < to && Position + buffer.Length > from ? throw new IOException("The drive reports an error.", error) : base.Read(buffer);
	}

	[Fact]
	public void APlaceThatTheDiskCannotRead_CostsOnlyTheEntriesAroundIt() {
		Save(500); // more than one block of 64 KB
		byte[] file = File.ReadAllBytes(Current);
		int bad = Middle(file, 99);
		int error = OperatingSystem.IsWindows() ? unchecked((int)0x80070017) : 5; // ERROR_CRC, EIO

		var entries = new HashSet<FileEntry>();
		var reader = new DatabaseFileReader(new FileWithABadPlace(file, bad, bad + 1, error));
		reader.ReadEntries(16, entries);

		Assert.Equal(1, reader.DamagedPlaces);
		Assert.InRange(entries.Count, 500 - 2 * 65536 / BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(16)), 499);
		Assert.DoesNotContain(entries, e => e._Path == Name(99));

		// A network drive that is gone has other errors. Its file is not damaged.
		int gone = OperatingSystem.IsWindows() ? unchecked((int)0x80070040) : 112; // ERROR_NETNAME_DELETED, EHOSTDOWN
		Assert.Throws<IOException>(() => new DatabaseFileReader(new FileWithABadPlace(file, bad, bad + 1, gone)).ReadEntries(16, []));
	}
}
