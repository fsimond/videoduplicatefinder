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
using VDF.IntegrationTests.Fixtures;

namespace VDF.IntegrationTests;

/// <summary>
/// A database takes hours to build. Four changed bytes discarded all of it in one of seven tries, and a scan that
/// could not open the file replaced it with the files it found itself.
/// </summary>
[Collection("Ffmpeg")]
public sealed class ScanWithDamagedDatabaseTests : ScanTestBase {
	readonly TimeSpan _timeout = DatabaseUtils.LockedFileTimeout;
	string Current => Path.Combine(DatabaseFolder, "ScannedFiles.db");

	public ScanWithDamagedDatabaseTests(FfmpegFixture fixture) : base(fixture) => DatabaseUtils.LockedFileTimeout = TimeSpan.Zero;

	public override void Dispose() {
		DatabaseUtils.LockedFileTimeout = _timeout;
		base.Dispose();
	}

	/// <summary>Like a new start of the program: the entries are not in memory.</summary>
	void ForgetEntries() {
		string other = Directory.CreateDirectory(Path.Combine(Videos, "..", "other")).FullName;
		DatabaseUtils.CustomDatabaseFolder = other;
		DatabaseUtils.InvalidateDatabaseFolder();
		Assert.True(DatabaseUtils.LoadDatabase());
	}

	static string[] ReadAgain() => DatabaseUtils.Database.Where(e => e.OsHash != "known").Select(e => Path.GetFileName(e.Path)).Order().ToArray();

	[SkippableFact]
	public async Task OnlyTheFilesOfDamagedEntries_AreReadAgain() {
		string[] copies = MakeCopies(6);
		await Scan();
		foreach (FileEntry entry in DatabaseUtils.Database)
			entry.OsHash = "known"; // a scan does not touch the entry of a file it knows
		DatabaseUtils.SaveDatabase();
		File.Delete(Path.Combine(DatabaseFolder, "ScannedFiles_backup.db"));
		byte[] content = File.ReadAllBytes(Current);
		string damaged = Path.GetFileName(DatabaseUtils.Database.Last().Path);
		int position = 16, middle = 0;
		while (BitConverter.ToInt32(content, position) is var length and not -1) {
			middle = position + length / 2;
			position += sizeof(int) + length;
		}
		content[middle] ^= 1; // of the last entry, in the picture data
		File.WriteAllBytes(Current, content);
		ForgetEntries();

		var engine = await Scan();

		Assert.Equal([damaged], ReadAgain());
		Assert.Equal(copies.Order(), Found(engine));
	}

	[SkippableFact]
	public async Task AScanThatCannotOpenItsDatabase_Stops_AndLeavesItAsItIs() {
		string[] copies = MakeCopies(3);
		await Scan();
		byte[] before = File.ReadAllBytes(Current);
		File.Delete(copies[2]); // the scan would come to another result
		ForgetEntries();

		var engine = new ScanEngine();
		Configure(engine.Settings);
		var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		engine.ScanDone += (_, _) => ended.TrySetResult(true);
		engine.ScanAborted += (_, _) => ended.TrySetResult(false);
		using (new FileStream(Current, FileMode.Open, FileAccess.Read, FileShare.None)) {
			engine.StartSearch();
			Assert.False(await ended.Task.WaitAsync(TimeSpan.FromSeconds(60)));
		}

		Assert.Contains(Current, engine.AbortReason);
		Assert.Equal(before, File.ReadAllBytes(Current));
		// The next one is as good as any other.
		Assert.Equal(copies.Take(2).Order(), Found(await Scan()));
	}

	// The desktop app has the entries in memory since it started, so it needs the file only at the end.
	[SkippableFact]
	public async Task AScanWithTheEntriesInMemory_DoesNotNeedTheFile() {
		string[] copies = MakeCopies(3);
		await Scan();
		foreach (FileEntry entry in DatabaseUtils.Database)
			entry.OsHash = "known";

		var engine = new ScanEngine();
		Configure(engine.Settings);
		var locked = new FileStream(Current, FileMode.Open, FileAccess.Read, FileShare.None);
		engine.FilesEnumerated += (_, _) => locked.Dispose();
		var ended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		engine.ScanDone += (_, _) => ended.TrySetResult(true);
		engine.ScanAborted += (_, _) => ended.TrySetResult(false);
		engine.StartSearch();

		Assert.True(await ended.Task.WaitAsync(TimeSpan.FromSeconds(60)), engine.AbortReason);
		Assert.Equal(copies.Order(), Found(engine));
		Assert.Empty(ReadAgain());
	}
}
