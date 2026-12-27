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
using VDF.GUI.Data;
using VDF.GUI.ViewModels;
using static VDF.GUI.Data.MessageBoxButtons;

namespace VDF.GUI.HeadlessTests;

/// <summary>
/// Deleting on real files in a temp folder, through the main window and its message boxes: when the user is
/// asked again, and that a file stays until the answer is Yes. Nothing here goes to the real recycle bin.
/// </summary>
public sealed class DeletionQuestionsTests : IDisposable {
	readonly string folder = Directory.CreateTempSubdirectory("vdf-questions-").FullName;
	readonly Guid group = Guid.NewGuid();

	public void Dispose() => Directory.Delete(folder, true);

	/// <summary>Runs on the shared main window with a database of its own, and puts everything back.</summary>
	Task Run(Func<MainWindowVM, Task> body, bool rememberDeleted = false) => HeadlessUi.Run(async () => {
		var (_, vm) = HeadlessUi.Shell();
		var settings = SettingsFile.Instance;
		(bool, bool) before = (settings.RememberDeletedContent, settings.BackupAfterListChanged);
		(settings.RememberDeletedContent, settings.BackupAfterListChanged) = (rememberDeleted, false);
		DatabaseUtils.CustomDatabaseFolder = folder;
		DatabaseUtils.InvalidateDatabaseFolder();
		DatabaseUtils.Database.Clear();
		vm.Duplicates.Clear();
		try { await body(vm); }
		finally {
			vm.Duplicates.Clear();
			vm.RebuildResultsList();
			(settings.RememberDeletedContent, settings.BackupAfterListChanged) = before;
			DatabaseUtils.Database.Clear();
			DatabaseUtils.CustomDatabaseFolder = null;
			DatabaseUtils.InvalidateDatabaseFolder();
			HeadlessUi.Pump();
		}
	});

	string NewFile(string name) {
		string path = Path.Combine(folder, name);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, name);
		return path;
	}

	void List(MainWindowVM vm, params (string Path, bool Checked)[] files) {
		foreach (var file in files)
			DatabaseUtils.Database.Add(new FileEntry { Path = file.Path, FileSize = 1 });
		vm.AddDuplicatesInBulk(files.Select(file => new DuplicateItemVM(new DuplicateItem {
			Path = file.Path, GroupId = group, Folder = folder, SizeLong = 16, Similarity = 100f
		}) { Checked = file.Checked }));
		vm.RebuildResultsList();
	}

	static string[] Database() => DatabaseUtils.Database.Select(e => Path.GetFileName(e.Path)).Order().ToArray();

	[Fact]
	public Task WhenTheKeptFileIsGone_TheUserIsAskedBeforeTheLastOneIsDeleted() => Run(async vm => {
		string last = NewFile("last.mp4"), gone = Path.Combine(folder, "gone.mp4");
		List(vm, (last, true), (gone, false));

		string[] questions = await MessageBoxes.Answer(vm.DeleteAsync(fromDisk: true, permanently: true), Yes, No);

		Assert.StartsWith("[NoButton] 1 file(s) were not deleted because no other copy was found", questions[1]);
		Assert.Contains(last, questions[1]);
		Assert.True(File.Exists(last));
		Assert.Equal(2, vm.Duplicates.Count);
		Assert.Equal(["gone.mp4", "last.mp4"], Database());

		await MessageBoxes.Answer(vm.DeleteAsync(fromDisk: true, permanently: true), Yes, Yes);

		Assert.False(File.Exists(last));
		Assert.Empty(vm.Duplicates);
		Assert.Equal(["gone.mp4"], Database());
	});

	[Fact]
	public Task OtherFilesOfTheSelection_AreDeletedWithoutWaitingForTheAnswer() => Run(async vm => {
		string a = NewFile("a.mp4"), b = NewFile("b.mp4"), last = NewFile("last.mp4");
		List(vm, (a, true), (b, false));
		vm.AddDuplicatesInBulk([
			new(new DuplicateItem { Path = last, GroupId = Guid.NewGuid(), Folder = folder }) { Checked = true }
		]);
		vm.AddDuplicatesInBulk([
			new(new DuplicateItem { Path = Path.Combine(folder, "gone.mp4"), GroupId = vm.Duplicates[^1].ItemInfo.GroupId, Folder = folder })
		]);

		string[] questions = await MessageBoxes.Answer(vm.DeleteAsync(fromDisk: true, permanently: true), Yes, No);

		Assert.Contains(last, questions[1]);
		Assert.DoesNotContain(a, questions[1]);
		Assert.Equal([b, last], Directory.GetFiles(folder, "*.mp4").Order());
		Assert.Equal(2, vm.Duplicates.Count); // the group of the last copy
	});

	[Fact]
	public Task AWholeGroup_IsDeletedWithoutASecondQuestion() => Run(async vm => {
		string a = NewFile("a.mp4"), b = NewFile("b.mp4");
		List(vm, (a, true), (b, true));

		await MessageBoxes.Answer(vm.DeleteAsync(fromDisk: true, permanently: true), Yes);

		Assert.False(File.Exists(a) || File.Exists(b));
		Assert.Empty(vm.Duplicates);
	});

	// "Remember deleted content" lists a new download next to the file that was deleted earlier. Deleting
	// the download again is what the feature is for.
	[Fact]
	public Task AFileThatWasDeletedBeforeTheScan_IsNoReasonToAsk() => Run(async vm => {
		string download = NewFile("download.mp4"), deletedEarlier = Path.Combine(folder, "deleted earlier.mp4");
		List(vm, (download, true), (deletedEarlier, false));

		await MessageBoxes.Answer(vm.DeleteAsync(fromDisk: true, permanently: true), Yes);

		Assert.False(File.Exists(download));
		Assert.Equal(["deleted earlier.mp4"], Database());
	}, rememberDeleted: true);

	[Fact]
	public Task AFileThatWentMissingSinceTheScan_IsAReasonToAsk() => Run(async vm => {
		string last = NewFile("last.mp4"), kept = NewFile("kept.mp4");
		List(vm, (last, true), (kept, false));
		File.Delete(kept);

		await MessageBoxes.Answer(vm.DeleteAsync(fromDisk: true, permanently: true), Yes, No);

		Assert.True(File.Exists(last));
	}, rememberDeleted: true);

	[Fact]
	public Task WithoutATrash_TheFileIsOnlyDeletedForGoodAfterAQuestion() => Run(async vm => {
		if (!OperatingSystem.IsWindows()) return;
		// The recycle bin does not take paths of this length, like files on network drives.
		string file = NewFile(Path.Combine(new string('x', 200), new string('y', 100) + ".mp4")), kept = NewFile("kept.mp4");
		List(vm, (file, true), (kept, false));

		string[] questions = await MessageBoxes.Answer(vm.DeleteAsync(fromDisk: true), Yes, No);

		Assert.StartsWith("[NoButton] 1 file(s) cannot be moved to the trash/recycle bin", questions[1]);
		Assert.Contains(file, questions[1]);
		Assert.True(File.Exists(file));
		Assert.Equal(2, vm.Duplicates.Count);

		await MessageBoxes.Answer(vm.DeleteAsync(fromDisk: true), Yes, Yes);

		Assert.False(File.Exists(file));
		Assert.True(File.Exists(kept));
		Assert.Empty(vm.Duplicates);
	});

	[Fact]
	public Task ALastCopyWithoutATrash_NeedsBothAnswers() => Run(async vm => {
		if (!OperatingSystem.IsWindows()) return;
		string file = NewFile(Path.Combine(new string('x', 200), new string('y', 100) + ".mp4"));
		List(vm, (file, true), (Path.Combine(folder, "gone.mp4"), false));

		await MessageBoxes.Answer(vm.DeleteAsync(fromDisk: true), Yes, Yes, No);
		Assert.True(File.Exists(file));

		await MessageBoxes.Answer(vm.DeleteAsync(fromDisk: true), Yes, Yes, Yes);
		Assert.False(File.Exists(file));
	});

	[Fact]
	public Task AFileThatIsAlreadyGone_LeavesTheListWithANotice() => Run(async vm => {
		string kept = NewFile("kept.mp4");
		List(vm, (Path.Combine(folder, "gone.mp4"), true), (kept, false));

		string[] boxes = await MessageBoxes.Answer(vm.DeleteAsync(fromDisk: true, permanently: true), Yes, Ok);

		Assert.Contains("could not be found on disk", boxes[1]);
		Assert.Empty(vm.Duplicates);
	});

	[Fact]
	public Task ALinkThatCannotBeMade_LeavesTheFile() => Run(async vm => {
		string file = NewFile("file.mp4"), kept = NewFile("kept.mp4");
		List(vm, (file, true), (kept, false));
		File.Delete(kept);

		string[] boxes = await MessageBoxes.Answer(vm.DeleteAsync(fromDisk: false, createHardLinksInstead: true), Yes, Ok);

		Assert.Contains("Removed 0 of 1 file(s); 1 failed", boxes[1]);
		Assert.Equal("file.mp4", File.ReadAllText(file));
		Assert.Equal(2, vm.Duplicates.Count);
	});

	[Fact]
	public Task ALink_LeadsToAFileThatIsNotChecked() => Run(async vm => {
		string file = NewFile("file.mp4"), alsoChecked = NewFile("also checked.mp4"), kept = NewFile("kept.mp4");
		List(vm, (file, true), (alsoChecked, true), (kept, false));

		// Only one row of the group is acted on, as with the selected rows of the list.
		await MessageBoxes.Answer(vm.DeleteAsync(fromDisk: false, toDelete: [vm.Duplicates[0]], createHardLinksInstead: true), Yes);

		Assert.True(HardLinkUtils.AreSameFile(file, kept));
		Assert.Equal("also checked.mp4", File.ReadAllText(alsoChecked));
		Assert.Equal(2, vm.Duplicates.Count);
	});

	[Fact]
	public Task RemovingFromTheList_AsksOnce_AndLeavesTheFiles() => Run(async vm => {
		string a = NewFile("a.mp4");
		List(vm, (a, true), (Path.Combine(folder, "gone.mp4"), false));

		await MessageBoxes.Answer(vm.DeleteAsync(fromDisk: false), Yes);

		Assert.True(File.Exists(a));
		Assert.Empty(vm.Duplicates);
	});
}
