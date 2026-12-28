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

using System.Reactive.Threading.Tasks;
using VDF.Core;
using VDF.Core.Utils;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;
using static VDF.GUI.Data.MessageBoxButtons;

namespace VDF.GUI.HeadlessTests;

/// <summary>
/// The Database menu works on the library of the folder in the settings, also when another one is in memory
/// because no scan has run since the folder was changed.
/// </summary>
public sealed class DatabaseMaintenanceTests : IDisposable {
	readonly string dir = Directory.CreateTempSubdirectory("vdf-maintenance-").FullName;
	readonly string configured, inMemory;

	public DatabaseMaintenanceTests() {
		configured = Directory.CreateDirectory(Path.Combine(dir, "configured")).FullName;
		inMemory = Directory.CreateDirectory(Path.Combine(dir, "in memory")).FullName;
	}

	public void Dispose() => Directory.Delete(dir, true);

	string Deleted => Path.Combine(dir, "deleted.mp4");
	string Present => Path.Combine(dir, "present.mp4");
	/// <summary>On a drive letter that is not in use, or a share that does not exist.</summary>
	static string Offline => OperatingSystem.IsWindows()
		? $@"{Enumerable.Range('D', 23).Select(c => (char)c).First(c => DriveInfo.GetDrives().All(d => d.Name[0] != c))}:\films\offline.mp4"
		: "/mnt/vdf-no-such-drive/films/offline.mp4";

	Task Run(Func<MainWindowVM, Task> body) => HeadlessUi.Run(async () => {
		var (_, vm) = HeadlessUi.Shell();
		var settings = SettingsFile.Instance;
		(string, bool) before = (settings.CustomDatabaseFolder, settings.RememberDeletedContent);
		try {
			File.WriteAllText(Present, "");
			foreach (string folder in new[] { configured, inMemory }) {
				Assert.True(await ScanEngine.LoadDatabase(folder));
				DatabaseUtils.Database.Clear();
				foreach (string path in new[] { Deleted, Present, Offline })
					DatabaseUtils.Database.Add(new FileEntry { Path = path, FileSize = 1 });
				ScanEngine.SaveDatabase();
			}
			(settings.CustomDatabaseFolder, settings.RememberDeletedContent) = (configured, false);
			await body(vm);
		}
		finally {
			(settings.CustomDatabaseFolder, settings.RememberDeletedContent) = before;
			DatabaseUtils.CustomDatabaseFolder = null;
			DatabaseUtils.InvalidateDatabaseFolder();
			DatabaseUtils.Database.Clear();
		}
	});

	static async Task<string[]> Stored(string folder) {
		Assert.True(await ScanEngine.LoadDatabase(folder));
		return DatabaseUtils.Database.Select(e => Path.GetFileName(e.Path)).Order().ToArray();
	}

	[Fact]
	public Task Clean_ActsOnTheConfiguredFolder_AndKeepsFilesOfMissingDrives() => Run(async vm => {
		vm.IsReadyToCompare = true;

		string[] boxes = await MessageBoxes.Answer(vm.CleanDatabaseCommand.Execute().ToTask(), Ok);

		Assert.Contains("Database cleaned!", boxes[0]);
		Assert.Contains("1 file(s) were kept in the database because their drive is not connected", boxes[0]);
		Assert.False(vm.IsBusy);
		Assert.False(vm.IsReadyToCompare); // the entries of the last scan are not in memory any more
		Assert.Equal(["offline.mp4", "present.mp4"], await Stored(configured));
		Assert.Equal(["deleted.mp4", "offline.mp4", "present.mp4"], await Stored(inMemory));
	});

	[Fact]
	public Task Clean_WithTheConfiguredFolderInMemory_KeepsTheScanReadyToCompare() => Run(async vm => {
		SettingsFile.Instance.CustomDatabaseFolder = inMemory;
		vm.IsReadyToCompare = true;

		await MessageBoxes.Answer(vm.CleanDatabaseCommand.Execute().ToTask(), Ok);

		Assert.True(vm.IsReadyToCompare);
		vm.IsReadyToCompare = false;
	});

	[Fact]
	public Task Clear_ActsOnTheConfiguredFolder() => Run(async vm => {
		await MessageBoxes.Answer(vm.ClearDatabaseCommand.Execute().ToTask(), Yes, Ok);

		Assert.Empty(await Stored(configured));
		Assert.Equal(3, (await Stored(inMemory)).Length);
	});

	/// <summary>Another program has the configured database open while the body runs.</summary>
	async Task WhileLocked(Func<Task> body) {
		var timeout = DatabaseUtils.LockedFileTimeout;
		DatabaseUtils.LockedFileTimeout = TimeSpan.Zero;
		try {
			using (new FileStream(Path.Combine(configured, "ScannedFiles.db"), FileMode.Open, FileAccess.Read, FileShare.None))
				await body();
		}
		finally {
			DatabaseUtils.LockedFileTimeout = timeout;
		}
	}

	// The second try found the entries "loaded" and went on with none: an empty database replaced the locked one.
	[Fact]
	public Task Clean_WithALockedDatabase_ChangesNothing_AndNamesTheReasonEachTime() => Run(async vm => {
		await WhileLocked(async () => {
			for (int i = 0; i < 2; i++) {
				string box = Assert.Single(await MessageBoxes.Answer(vm.CleanDatabaseCommand.Execute().ToTask(), Ok));
				Assert.Contains("Failed to load database of scanned files", box);
				Assert.Contains("nothing was changed", box);
			}
		});

		Assert.Equal(3, (await Stored(configured)).Length);
		Assert.Equal(3, (await Stored(inMemory)).Length);
	});

	[Fact]
	public Task ADamagedDatabase_IsRepaired_AndTheUserIsTold() => Run(async vm => {
		string file = Path.Combine(configured, "ScannedFiles.db");
		byte[] content = File.ReadAllBytes(file);
		content[^10] ^= 1; // in the last entry
		File.WriteAllBytes(file, content);

		string[] boxes = await MessageBoxes.Answer(vm.CleanDatabaseCommand.Execute().ToTask(), Ok, Ok);

		Assert.Contains("was damaged and has been repaired", boxes[0]);
		Assert.Contains("2 entries were recovered", boxes[0]);
		Assert.Contains("Database cleaned!", boxes[1]);
	});

	// It just ended, without a word.
	[Fact]
	public Task AScanThatFails_SaysWhy() => Run(async vm => {
		await WhileLocked(async () => {
			DatabaseUtils.Database.Clear();
			vm.Scanner.Settings.CustomDatabaseFolder = configured;
			var ended = new TaskCompletionSource();
			vm.Scanner.ScanAborted += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => ended.TrySetResult(), Avalonia.Threading.DispatcherPriority.Background);

			vm.Scanner.StartCompare(); // needs no FFmpeg

			Assert.Contains("nothing was changed", Assert.Single(await MessageBoxes.Answer(ended.Task, Ok)));
		});
		vm.Scanner.Settings.CustomDatabaseFolder = string.Empty;
	});

	[Fact]
	public Task WithoutTheConfiguredFolder_NothingIsTouched() => Run(async vm => {
		SettingsFile.Instance.CustomDatabaseFolder = Path.Combine(dir, "unplugged");

		foreach (var command in new[] { vm.CleanDatabaseCommand, vm.ClearDatabaseCommand, vm.PruneGhostEntriesCommand, vm.EditDataBaseCommand, vm.ImportDataBaseFromJsonCommand })
			Assert.Contains("The custom database folder does not exist!", Assert.Single(await MessageBoxes.Answer(command.Execute().ToTask(), Ok)));

		Assert.Equal(3, (await Stored(configured)).Length);
		Assert.Equal(3, (await Stored(inMemory)).Length);
	});
}
