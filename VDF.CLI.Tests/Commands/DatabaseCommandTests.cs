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

using System.CommandLine;
using System.Text.Json;
using VDF.CLI.Commands;
using VDF.Core;
using VDF.Core.Utils;

namespace VDF.CLI.Tests.Commands;

// The end-to-end tests invoke the command actions, which mutate the process-wide
// DatabaseUtils state. They live in one collection so xUnit runs them serially, and
// each one resets that state in a finally block.
[Collection("DatabaseUtils")]
public class DatabaseCommandTests {
	[Fact]
	public void DbCommand_Registers_Export_Subcommand() {
		var cmd = DatabaseCommand.Build();
		var export = cmd.Subcommands.FirstOrDefault(c => c.Name == "export");
		Assert.NotNull(export);
		Assert.Equal("Export the scan database to a JSON file (includes fingerprints, media info, and perceptual hashes).",
			export.Description);
	}

	[Fact]
	public void DbExport_Parses_Output_Option() {
		var cmd = DatabaseCommand.Build();
		var root = new RootCommand { cmd };
		var result = root.Parse("db export -o /tmp/test.json");
		Assert.Empty(result.Errors);
	}

	[Fact]
	public void DbExport_Parses_Pretty_Flag() {
		var cmd = DatabaseCommand.Build();
		var root = new RootCommand { cmd };
		var result = root.Parse("db export -o /tmp/test.json --pretty");
		Assert.Empty(result.Errors);
	}

	[Fact]
	public void DbExport_MissingOutput_IsParseError() {
		var cmd = DatabaseCommand.Build();
		var root = new RootCommand { cmd };
		var result = root.Parse("db export");
		Assert.NotEmpty(result.Errors);
	}

	[Fact]
	public async Task DbExport_WritesValidJson_AndReturnsZero() {
		string dir = NewTempDir();
		string outFile = Path.Combine(dir, "export.json");
		try {
			SeedDatabase(dir, "alpha-export-entry.mp4", "beta-export-entry.mkv");

			int exit = await InvokeAsync($"db export -o \"{outFile}\" --db \"{dir}\" --pretty");

			Assert.Equal(0, exit);
			Assert.True(File.Exists(outFile));
			string json = File.ReadAllText(outFile);
			// Must be parseable and carry the seeded entries.
			using var doc = JsonDocument.Parse(json);
			Assert.Contains("alpha-export-entry", json);
			Assert.Contains("beta-export-entry", json);
			// --pretty must produce indented output.
			Assert.Contains("\n", json);
		}
		finally {
			ResetDatabaseState();
			TryDelete(dir);
		}
	}

	[Fact]
	public void DbCommand_Registers_ExportGrayBytes_Subcommand() {
		var cmd = DatabaseCommand.Build();
		var export = cmd.Subcommands.FirstOrDefault(c => c.Name == "export-graybytes");
		Assert.NotNull(export);
	}

	[Fact]
	public async Task DbExportGrayBytes_WritesPathScrubbedJson_AndReturnsZero() {
		string dir = NewTempDir();
		string outFile = Path.Combine(dir, "graybytes.json");
		try {
			// Seed a single entry with a recognizable path and a real gray frame.
			DatabaseUtils.CustomDatabaseFolder = dir;
			DatabaseUtils.InvalidateDatabaseFolder();
			DatabaseUtils.Database.Clear();
			var entry = new FileEntry { Path = "super-secret-filename-xyz.mp4", FileSize = 1234 };
			byte[] frame = new byte[1024];
			for (int i = 0; i < frame.Length; i++) frame[i] = (byte)(i % 256);
			entry.grayBytes[0] = frame;
			DatabaseUtils.Database.Add(entry);
			DatabaseUtils.SaveDatabase();

			int exit = await InvokeAsync($"db export-graybytes -o \"{outFile}\" --db \"{dir}\"");

			Assert.Equal(0, exit);
			Assert.True(File.Exists(outFile));
			string json = File.ReadAllText(outFile);
			// Privacy: the path must NOT appear anywhere.
			Assert.DoesNotContain("super-secret-filename-xyz", json);
			// But the gray frame must be present and round-trip to 1024 bytes.
			using var doc = JsonDocument.Parse(json);
			Assert.Equal(1, doc.RootElement.GetProperty("entryCount").GetInt32());
			var gf = doc.RootElement.GetProperty("entries")[0].GetProperty("grayFrames")[0].GetString();
			Assert.Equal(1024, Convert.FromBase64String(gf!).Length);
		}
		finally {
			ResetDatabaseState();
			TryDelete(dir);
		}
	}

	[Fact]
	public async Task DbExport_EmptyDatabase_ReturnsOne() {
		string dir = NewTempDir();
		string outFile = Path.Combine(dir, "export.json");
		try {
			// Empty folder: no database file, no entries.
			ResetDatabaseState();
			DatabaseUtils.CustomDatabaseFolder = dir;
			DatabaseUtils.InvalidateDatabaseFolder();

			int exit = await InvokeAsync($"db export -o \"{outFile}\" --db \"{dir}\"");

			Assert.Equal(1, exit);
			Assert.False(File.Exists(outFile));
		}
		finally {
			ResetDatabaseState();
			TryDelete(dir);
		}
	}

	[Fact]
	public async Task DbClear_Aborted_ReturnsOne() {
		string dir = NewTempDir();
		var savedIn = Console.In;
		try {
			SeedDatabase(dir, "to-keep.mp4");
			// Simulate a user (or non-interactive pipe) that does not type "yes".
			Console.SetIn(new StringReader("no\n"));

			int exit = await InvokeAsync($"db clear --db \"{dir}\"");

			Assert.Equal(1, exit);
			// Nothing was deleted.
			DatabaseUtils.InvalidateDatabaseFolder();
			Assert.True(DatabaseUtils.LoadDatabase());
			Assert.Single(DatabaseUtils.Database);
		}
		finally {
			Console.SetIn(savedIn);
			ResetDatabaseState();
			TryDelete(dir);
		}
	}

	[Fact]
	public async Task DbClear_WithYes_ClearsAndReturnsZero() {
		string dir = NewTempDir();
		try {
			SeedDatabase(dir, "doomed.mp4");

			int exit = await InvokeAsync($"db clear --yes --db \"{dir}\"");

			Assert.Equal(0, exit);
			DatabaseUtils.InvalidateDatabaseFolder();
			Assert.True(DatabaseUtils.LoadDatabase());
			Assert.Empty(DatabaseUtils.Database);
		}
		finally {
			ResetDatabaseState();
			TryDelete(dir);
		}
	}

	[Fact]
	public async Task DbClean_ReturnsZero() {
		string dir = NewTempDir();
		try {
			SeedDatabase(dir, "present.mp4");

			int exit = await InvokeAsync($"db clean --db \"{dir}\"");

			Assert.Equal(0, exit);
		}
		finally {
			ResetDatabaseState();
			TryDelete(dir);
		}
	}

	// Without the drive the custom folder is on, the default database took its place without a word:
	// "db clear" wiped it, and a scan started the library over in it.
	[Theory]
	[InlineData("db clean")]
	[InlineData("db clear --yes")]
	[InlineData("db export -o unused.json")]
	[InlineData("scan --include .")]
	[InlineData("compare --include .")]
	[InlineData("scan-and-compare --include .")]
	public async Task AMissingDatabaseFolder_IsAnError_AndNoOtherDatabaseIsTouched(string command) {
		string dir = NewTempDir(), missing = Path.Combine(dir, "unplugged");
		try {
			SeedDatabase(dir, "to-keep.mp4");

			int exit = await InvokeAsync($"{command} --db \"{missing}\"");

			Assert.Equal(1, exit);
			Assert.False(Directory.Exists(missing));
			Assert.True(DatabaseUtils.IsLoaded(dir));
			Assert.Single(DatabaseUtils.Database);
		}
		finally {
			ResetDatabaseState();
			TryDelete(dir);
		}
	}

	[Theory]
	[InlineData("db clean")]
	[InlineData("db clear --yes")]
	[InlineData("db export -o unused.json")]
	public async Task AnUnreadableDatabase_IsAnError_AndIsSetAside(string command) {
		string dir = NewTempDir(), file = Path.Combine(dir, "ScannedFiles.db");
		try {
			ResetDatabaseState();
			File.WriteAllText(file, "This is not a database.");

			int exit = await InvokeAsync($"{command} --db \"{dir}\"");

			Assert.Equal(1, exit);
			Assert.False(File.Exists(file)); // no empty one in its place
			Assert.Equal("This is not a database.", File.ReadAllText(Path.Combine(dir, "ScannedFiles._DAMAGED.db")));
		}
		finally {
			ResetDatabaseState();
			TryDelete(dir);
		}
	}

	/// <summary>Runs a command and returns what it printed for the user, with its exit code in front.</summary>
	static async Task<string> RunAndRead(string commandLine) {
		var standardError = Console.Error;
		var printed = new StringWriter();
		Console.SetError(TextWriter.Synchronized(printed));
		try {
			return $"{await InvokeAsync(commandLine)}: {printed}";
		}
		finally {
			Console.SetError(standardError);
		}
	}

	// Another program had the file open: the command failed with a note about a damaged database, and a
	// scan went on without it and replaced it.
	[Theory]
	[InlineData("db clean")]
	[InlineData("db clear --yes")]
	[InlineData("compare")]
	public async Task ALockedDatabase_IsAnErrorThatNamesTheReason_AndChangesNothing(string command) {
		string dir = NewTempDir(), file = Path.Combine(dir, "ScannedFiles.db");
		var timeout = DatabaseUtils.LockedFileTimeout;
		try {
			SeedDatabase(dir, "to-keep.mp4");
			byte[] before = File.ReadAllBytes(file);
			ForgetEntries();
			DatabaseUtils.LockedFileTimeout = TimeSpan.Zero;
			using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None)) {
				string output = await RunAndRead($"{command} --db \"{dir}\"");

				Assert.StartsWith("1: ", output);
				Assert.Contains("could not be read, and nothing was changed", output);
				Assert.Contains(file, output);
			}
			Assert.Equal([file], Directory.GetFiles(dir));
			Assert.Equal(before, File.ReadAllBytes(file));
		}
		finally {
			DatabaseUtils.LockedFileTimeout = timeout;
			ResetDatabaseState();
			TryDelete(dir);
		}
	}

	[Theory]
	[InlineData("db export -o unused.json", "Warning: The database was damaged. 1 entries were recovered")]
	[InlineData("compare", "[scan] The database was damaged. 1 entries were recovered")]
	public async Task ADamagedDatabase_IsRepaired_AndTheUserIsTold(string command, string message) {
		string dir = NewTempDir(), file = Path.Combine(dir, "ScannedFiles.db");
		try {
			SeedDatabase(dir, "first.mp4", "second.mp4");
			byte[] content = File.ReadAllBytes(file);
			content[^10] ^= 1; // in the last entry
			File.WriteAllBytes(file, content);
			ForgetEntries();

			string output = await RunAndRead($"{command.Replace("unused.json", $"\"{Path.Combine(dir, "unused.json")}\"")} --db \"{dir}\"");

			Assert.StartsWith("0: ", output);
			Assert.Equal(2, output.Split(message).Length); // once
			Assert.EndsWith("first.mp4", Assert.Single(DatabaseUtils.Database).Path);
			Assert.Equal(content, File.ReadAllBytes(Path.Combine(dir, "ScannedFiles._DAMAGED.db")));
		}
		finally {
			ResetDatabaseState();
			TryDelete(dir);
		}
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)] // deleted by hand before
	public async Task DbClear_AlsoDeletesTheBackup(bool databaseExists) {
		string dir = NewTempDir(), file = Path.Combine(dir, "ScannedFiles.db"), backup = Path.Combine(dir, "ScannedFiles_backup.db");
		try {
			SeedDatabase(dir, "private.mp4");
			DatabaseUtils.SaveDatabase();
			Assert.True(File.Exists(backup));
			if (!databaseExists)
				File.Delete(file);
			ForgetEntries();

			Assert.Equal(0, await InvokeAsync($"db clear --yes --db \"{dir}\""));

			Assert.Equal(databaseExists, File.Exists(file));
			Assert.False(File.Exists(backup));
		}
		finally {
			ResetDatabaseState();
			TryDelete(dir);
		}
	}

	[Fact]
	public async Task DbClean_KeepsFilesOfDrivesThatAreNotConnected() {
		string dir = NewTempDir();
		try {
			string offline = OperatingSystem.IsWindows()
				? $@"{Enumerable.Range('D', 23).Select(c => (char)c).First(c => DriveInfo.GetDrives().All(d => d.Name[0] != c))}:\films\offline.mp4"
				: "/mnt/vdf-no-such-drive/films/offline.mp4";
			SeedDatabase(dir, Path.Combine(dir, "deleted.mp4"), offline);

			Assert.Equal(0, await InvokeAsync($"db clean --db \"{dir}\""));

			Assert.Equal(offline, Assert.Single(DatabaseUtils.Database).Path);
		}
		finally {
			ResetDatabaseState();
			TryDelete(dir);
		}
	}

	static Task<int> InvokeAsync(string commandLine) {
		var root = new RootCommand { DatabaseCommand.Build(), ScanCommand.Build(), CompareCommand.Build(), ScanAndCompareCommand.Build() };
		return root.Parse(commandLine).InvokeAsync();
	}

	static string NewTempDir() {
		string dir = Path.Combine(Path.GetTempPath(), $"vdf-cli-dbtest-{Guid.NewGuid():N}");
		Directory.CreateDirectory(dir);
		return dir;
	}

	static void SeedDatabase(string dir, params string[] paths) {
		DatabaseUtils.CustomDatabaseFolder = dir;
		DatabaseUtils.InvalidateDatabaseFolder();
		DatabaseUtils.Database.Clear();
		foreach (var p in paths)
			DatabaseUtils.Database.Add(new FileEntry { Path = p, FileSize = 1234 });
		DatabaseUtils.SaveDatabase();
	}

	/// <summary>Like a new start of the program, whose memory has the entries of no library or of another one.</summary>
	static void ForgetEntries() {
		string other = NewTempDir();
		DatabaseUtils.CustomDatabaseFolder = other;
		DatabaseUtils.InvalidateDatabaseFolder();
		Assert.True(DatabaseUtils.LoadDatabase());
		TryDelete(other);
	}

	static void ResetDatabaseState() {
		DatabaseUtils.Database.Clear();
		DatabaseUtils.CustomDatabaseFolder = null;
		DatabaseUtils.InvalidateDatabaseFolder();
	}

	static void TryDelete(string dir) {
		try { Directory.Delete(dir, recursive: true); } catch { }
	}
}
