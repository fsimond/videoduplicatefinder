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
using VDF.Web.Services;

namespace VDF.Web.Tests.Services;

/// <summary>Deleting, linking and database maintenance of the web app, on real files in a temp folder.</summary>
[Collection("WebSettingsOverride")]
public sealed class ScanServiceFileTests : IDisposable {
	readonly ScanService scan;
	readonly string dir = Directory.CreateTempSubdirectory("vdf-web-files-").FullName;
	readonly Guid group = Guid.NewGuid();

	public ScanServiceFileTests() {
		WebSettingsService.TestOverrideSettingsPath = Path.Combine(dir, "web-settings.json");
		scan = new ScanService(new WebSettingsService());
		UseDatabase(dir);
	}

	public void Dispose() {
		scan.Dispose();
		WebSettingsService.TestOverrideSettingsPath = null;
		UseDatabase(null);
		Directory.Delete(dir, recursive: true);
	}

	static void UseDatabase(string? folder) {
		DatabaseUtils.CustomDatabaseFolder = folder;
		DatabaseUtils.InvalidateDatabaseFolder();
		DatabaseUtils.Database.Clear();
	}

	DuplicateItem Add(string name, bool onDisk = true, float similarity = 100f, Guid? inGroup = null) {
		string path = Path.Combine(dir, name);
		if (onDisk) {
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			File.WriteAllText(path, name);
		}
		var item = new DuplicateItem { Path = path, GroupId = inGroup ?? group, SizeLong = 10, Similarity = similarity };
		scan.Engine.Duplicates.Add(item);
		DatabaseUtils.Database.Add(new FileEntry { Path = path, FileSize = 10 });
		return item;
	}

	static string[] Database() => DatabaseUtils.Database.Select(e => Path.GetFileName(e.Path)).Order().ToArray();

	[Fact]
	public async Task Delete_LeavesTheLastCopy_AndSaysWhy() {
		var last = Add("last.mp4");
		var gone = Add("gone.mp4", onDisk: false);

		var result = await scan.DeleteItemsAsync([last], permanent: true);

		Assert.Equal((0, 1, 0L), (result.Done, result.Failed, result.FreedBytes));
		Assert.Contains("no other copy was found", Assert.Single(result.Errors));
		Assert.True(File.Exists(last.Path));
		Assert.Equal([last, gone], scan.Duplicates.OrderByDescending(d => d.Path));
		Assert.Equal(["gone.mp4", "last.mp4"], Database());

		// The whole group is a clear statement.
		result = await scan.DeleteItemsAsync([last, gone], permanent: true);

		Assert.Equal((1, 0, 1), (result.Done, result.Failed, result.Missing));
		Assert.False(File.Exists(last.Path));
		Assert.Empty(scan.Duplicates);
		Assert.Empty(Database());
	}

	[Fact]
	public async Task Delete_GoesOnWithTheOtherGroups() {
		Guid other = Guid.NewGuid();
		var last = Add("last.mp4");
		Add("gone.mp4", onDisk: false);
		var copy = Add("copy.mp4", inGroup: other);
		var kept = Add("kept.mp4", inGroup: other);

		var result = await scan.DeleteItemsAsync([last, copy], permanent: true);

		Assert.Equal((1, 1, 10L), (result.Done, result.Failed, result.FreedBytes));
		Assert.False(File.Exists(copy.Path));
		Assert.True(File.Exists(kept.Path));
		Assert.Equal(group, Assert.Single(scan.Duplicates.Select(d => d.GroupId).Distinct()));
	}

	// It would clear the results that tell which files stay.
	[Fact]
	public async Task AScan_DoesNotStartDuringADeletion() {
		var copy = Add("copy.mp4");
		Add("kept.mp4");
		Add("third.mp4");
		scan.StateChanged += () => {
			if (scan.FileOpRunning && scan.State != ScanState.Error)
				_ = scan.StartScanAndCompare();
		};

		var result = await scan.DeleteItemsAsync([copy], permanent: true);

		Assert.Equal(ScanState.Error, scan.State);
		Assert.Contains("Start the scan when it is done", scan.ErrorMessage);
		Assert.Equal((1, 0), (result.Done, result.Failed));
		Assert.Equal(["kept.mp4", "third.mp4"], scan.Duplicates.Select(d => Path.GetFileName(d.Path)).Order());
	}

	[Fact]
	public async Task MoveToTrash_WithoutATrash_LeavesTheFile() {
		if (!OperatingSystem.IsWindows()) return;
		// The recycle bin does not take paths of this length, like files on network drives.
		var file = Add(Path.Combine(new string('x', 200), new string('y', 100) + ".mp4"));
		Add("kept.mp4");

		var result = await scan.DeleteItemsAsync([file], permanent: false);

		Assert.Equal((0, 1), (result.Done, result.Failed));
		Assert.Contains("cannot be moved to the trash", Assert.Single(result.Errors));
		Assert.True(File.Exists(file.Path));
		Assert.Equal(2, scan.Duplicates.Count);
	}

	[Fact]
	public async Task Links_LeadToTheBestFileThatIsThere() {
		var file = Add("file.mp4");
		Add("best but gone.mp4", onDisk: false, similarity: 99f);
		Add("worse.mp4", similarity: 90f);
		var better = Add("better.mp4", similarity: 95f);

		var result = await scan.CreateLinksAsync([file], hardLinks: true);

		Assert.Equal((1, 0), (result.Done, result.Failed));
		Assert.True(HardLinkUtils.AreSameFile(file.Path, better.Path));
		Assert.DoesNotContain(file, scan.Duplicates);
	}

	/// <summary>A group can contain a file that matches only some of the others: here x and y do not match each other.</summary>
	(DuplicateItem X, DuplicateItem Between, DuplicateItem Y) AddThree() {
		DuplicateItem x = Add("x.mp4", similarity: 99f), between = Add("between.mp4", similarity: 95f), y = Add("y.mp4", similarity: 90f);
		(x.NumberInGroup, between.NumberInGroup, y.NumberInGroup) = (1, 2, 3);
		y.MatchesOnly = [2];
		return (x, between, y);
	}

	[Fact]
	public async Task Links_LeadOnlyToAFileThatMatches() {
		var (x, between, y) = AddThree();

		var result = await scan.CreateLinksAsync([y], hardLinks: true);
		Assert.Equal((1, 0), (result.Done, result.Failed));
		Assert.True(HardLinkUtils.AreSameFile(y.Path, between.Path)); // x is more similar, but not to y

		scan.Engine.Duplicates.Clear();
		(x, between, y) = AddThree();
		result = await scan.CreateLinksAsync([y, between], hardLinks: true);
		Assert.Equal((1, 1), (result.Done, result.Failed));
		Assert.True(HardLinkUtils.AreSameFile(between.Path, x.Path));
		Assert.Contains("y.mp4: every file of the group is selected or does not match it", Assert.Single(result.Errors));
		Assert.Equal("y.mp4", File.ReadAllText(y.Path));
	}

	[Fact]
	public async Task Delete_LeavesAFile_WhenTheOneThatMatchesItIsGone() {
		var (x, between, y) = AddThree();
		File.Delete(between.Path);

		var result = await scan.DeleteItemsAsync([y], permanent: true);

		Assert.Equal((0, 1), (result.Done, result.Failed));
		Assert.Contains("no other copy was found", Assert.Single(result.Errors));
		Assert.True(File.Exists(y.Path) && File.Exists(x.Path));
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task Links_ThatCannotBeMade_LeaveTheFile(bool wholeGroup) {
		var file = Add("file.mp4");
		var other = Add("other.mp4", onDisk: wholeGroup);

		var result = await scan.CreateLinksAsync(wholeGroup ? [file, other] : [file], hardLinks: true);

		Assert.Equal((0, wholeGroup ? 2 : 1), (result.Done, result.Failed));
		Assert.NotEmpty(result.Errors);
		Assert.Equal("file.mp4", File.ReadAllText(file.Path));
		Assert.Equal(2, scan.Duplicates.Count);
	}

	// ── Database maintenance ────────────────────────────────────────────

	/// <summary>A database with one deleted file, one that is there and one on a drive that is not connected.</summary>
	string NewDatabase(string name) {
		string folder = Directory.CreateDirectory(Path.Combine(dir, name)).FullName;
		string present = Path.Combine(folder, "present.mp4");
		File.WriteAllText(present, "");
		UseDatabase(folder);
		string offline = OperatingSystem.IsWindows()
			? $@"{Enumerable.Range('D', 23).Select(c => (char)c).First(c => DriveInfo.GetDrives().All(d => d.Name[0] != c))}:\films\offline.mp4"
			: "/mnt/vdf-no-such-drive/films/offline.mp4";
		foreach (string path in new[] { Path.Combine(folder, "deleted.mp4"), present, offline })
			DatabaseUtils.Database.Add(new FileEntry { Path = path, FileSize = 1 });
		DatabaseUtils.SaveDatabase();
		return folder;
	}

	static async Task<string[]> Stored(string folder) {
		Assert.True(await ScanEngine.LoadDatabase(folder));
		return Database();
	}

	// No scan has run since the start: another database is in memory than the one in the settings.
	[Fact]
	public async Task Maintenance_ActsOnTheConfiguredDatabase_BeforeTheFirstScan() {
		string configured = NewDatabase("configured"), other = NewDatabase("other");
		scan.Settings.CustomDatabaseFolder = configured;

		Assert.Equal((1, 1), await scan.CleanDatabaseAsync());
		Assert.Equal(["offline.mp4", "present.mp4"], await Stored(configured));

		Assert.Equal(3, (await Stored(other)).Length);
		await scan.ClearDatabaseAsync();
		Assert.Empty(await Stored(configured));
		Assert.Equal(["deleted.mp4", "offline.mp4", "present.mp4"], await Stored(other));
	}

	[Fact]
	public async Task WithoutTheConfiguredFolder_NothingIsTouched_AndNoScanStarts() {
		string other = NewDatabase("other"), missing = Path.Combine(dir, "unplugged");
		scan.Settings.CustomDatabaseFolder = missing;
		scan.Settings.IncludeList.Add(other);

		Assert.Contains(missing, (await Assert.ThrowsAsync<DirectoryNotFoundException>(scan.CleanDatabaseAsync)).Message);
		await Assert.ThrowsAsync<DirectoryNotFoundException>(scan.ClearDatabaseAsync);
		await scan.StartScanAndCompare();

		Assert.Equal(ScanState.Error, scan.State);
		Assert.Contains(missing, scan.ErrorMessage);
		Assert.Equal(3, (await Stored(other)).Length);
	}

	[Fact]
	public async Task Maintenance_AndAScan_DoNotRunAtTheSameTime() {
		scan.Settings.CustomDatabaseFolder = NewDatabase("configured");
		scan.Settings.UseAiMatching = true; // the scan waits for the download, before it touches anything
		var download = new TaskCompletionSource();
		scan.DownloadAiComponents = _ => download.Task;
		VDF.Core.AI.AiComponents.TestAiFolder.Value = Path.Combine(dir, "no ai");
		try {
			Task running = scan.StartScanAndCompare();
			Assert.Equal(ScanState.Scanning, scan.State);

			await Assert.ThrowsAsync<InvalidOperationException>(scan.CleanDatabaseAsync);
			await Assert.ThrowsAsync<InvalidOperationException>(scan.ClearDatabaseAsync);

			scan.Stop();
			download.SetResult();
			await running;
			Assert.Equal(ScanState.Aborted, scan.State);
			Assert.Equal((1, 1), await scan.CleanDatabaseAsync());
		}
		finally { VDF.Core.AI.AiComponents.TestAiFolder.Value = null; }
	}
}
