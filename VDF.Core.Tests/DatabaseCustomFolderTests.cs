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

namespace VDF.Core.Tests;

[Collection("DatabaseUtils")] // redirects the process-wide database folder — never run parallel to other DB tests
public class DatabaseCustomFolderTests {

	/// <summary>Runs with two empty folders and restores the default location for the rest of the suite.</summary>
	static async Task WithTwoFolders(Func<string, string, Task> test) {
		string dir = Directory.CreateTempSubdirectory("vdf-dbfolders-").FullName;
		DatabaseUtils.Database.Clear();
		try {
			await test(Directory.CreateDirectory(Path.Combine(dir, "films")).FullName, Directory.CreateDirectory(Path.Combine(dir, "photos")).FullName);
		}
		finally {
			DatabaseUtils.CustomDatabaseFolder = null;
			DatabaseUtils.InvalidateDatabaseFolder();
			DatabaseUtils.Database.Clear();
			Directory.Delete(dir, recursive: true);
		}
	}

	static async Task<string[]> Load(string folder) {
		Assert.True(await ScanEngine.LoadDatabase(folder));
		return DatabaseUtils.Database.Select(e => Path.GetFileName(e.Path)).ToArray();
	}

	static void AddAndSave(string path) {
		DatabaseUtils.Database.Add(new FileEntry { Path = path, FileSize = 1 });
		ScanEngine.SaveDatabase();
	}

	// Every folder has its own library. A new, empty folder got the entries of the one used before,
	// and the next "Clean database" or scan went on with the mixture.
	[Fact]
	public Task AnotherFolder_StartsEmpty_AndTheFirstOneKeepsItsEntries() => WithTwoFolders(async (films, photos) => {
		Assert.Empty(await Load(films));
		AddAndSave("film.mp4");

		Assert.Empty(await Load(photos));
		AddAndSave("photo.jpg");

		Assert.Equal(["film.mp4"], await Load(films));
		Assert.Equal(["photo.jpg"], await Load(photos));
	});

	[Fact]
	public Task LoadingTheSameFolderAgain_KeepsWhatIsNotSavedYet() => WithTwoFolders(async (films, _) => {
		await Load(films);
		DatabaseUtils.Database.Add(new FileEntry { Path = "film.mp4", FileSize = 1 });

		Assert.Equal(["film.mp4"], await Load(films + Path.DirectorySeparatorChar));
	});

	[Fact]
	public Task IsLoaded_KnowsWhichFolderIsInMemory() => WithTwoFolders(async (films, photos) => {
		await Load(films);

		Assert.True(DatabaseUtils.IsLoaded(films));
		Assert.True(DatabaseUtils.IsLoaded(films + Path.DirectorySeparatorChar));
		Assert.False(DatabaseUtils.IsLoaded(photos));
		Assert.False(DatabaseUtils.IsLoaded(null));
	});

	// The default folder took the place of a missing one, so a scan without the USB drive started over
	// and wrote its results to another library.
	[Fact]
	public Task AScanWithAMissingFolder_StopsWithAnError_InsteadOfUsingTheDefaultOne() => WithTwoFolders(async (films, photos) => {
		await Load(films);
		AddAndSave("film.mp4");
		string missing = Path.Combine(photos, "unplugged");
		Assert.True(CoreUtils.IsDatabaseFolderMissing(missing));
		Assert.False(CoreUtils.IsDatabaseFolderMissing(""));
		Assert.False(CoreUtils.IsDatabaseFolderMissing(photos));

		foreach (bool compareOnly in new[] { false, true }) {
			var engine = new ScanEngine();
			engine.Settings.CustomDatabaseFolder = missing;
			engine.Settings.IncludeList.Add(photos);
			var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
			engine.ScanAborted += (_, _) => aborted.TrySetResult();
			engine.ScanDone += (_, _) => aborted.TrySetException(new InvalidOperationException("the scan ran"));

			if (compareOnly) {
				DatabaseUtils.Database.Clear(); // it would compare what is in memory
				engine.StartCompare();
			}
			else
				engine.StartSearch();
			await aborted.Task.WaitAsync(TimeSpan.FromSeconds(30));

			Assert.False(Directory.Exists(missing));
			Assert.True(DatabaseUtils.IsLoaded(films));
		}
	});

	// Regression for the startup path: LoadDatabase(customFolder) must make the custom
	// folder the active database location — before the fix only the first scan did, so
	// every pre-scan consumer read the default-location database.
	[Fact]
	public async Task LoadDatabaseWithCustomFolder_MakesItTheActiveLocation() {
		string custom = Path.Combine(Path.GetTempPath(), "vdf-dbfolder-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(custom);
		try {
			Assert.True(await ScanEngine.LoadDatabase(custom));
			ScanEngine.SaveDatabase();
			Assert.True(File.Exists(Path.Combine(custom, "ScannedFiles.db")),
				"database was not written to the custom folder");
		}
		finally {
			// restore the default location for the rest of the suite
			DatabaseUtils.CustomDatabaseFolder = null;
			DatabaseUtils.InvalidateDatabaseFolder();
			try { Directory.Delete(custom, recursive: true); } catch (Exception) { }
		}
	}
}
