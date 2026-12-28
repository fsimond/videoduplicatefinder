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

using System.Reactive;
using System.Reactive.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.VisualTree;
using ReactiveUI;
using VDF.Core;
using VDF.Core.Utils;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;
using VDF.GUI.Views;
using static VDF.GUI.Data.MessageBoxButtons;

namespace VDF.GUI.HeadlessTests;

/// <summary>
/// What the user marked as "not a match" stays that way when another file joins the group. Works on the real main
/// window with a database folder of its own; the files are real, but only the database knows their pictures.
/// </summary>
public sealed class NotAMatchTests : IDisposable {
	readonly string dir = Directory.CreateTempSubdirectory("vdf-not-a-match-").FullName;

	public void Dispose() => Directory.Delete(dir, true);

	string PathOf(string name) => Path.Combine(dir, name + ".jpg");
	string MarksFile => Path.Combine(dir, "BlacklistedGroups.json");

	Task Run(Func<MainWindowVM, Task> body, bool rememberDeleted = false) => HeadlessUi.Run(async () => {
		var (_, vm) = HeadlessUi.Shell();
		var settings = SettingsFile.Instance;
		var before = (settings.CustomDatabaseFolder, settings.IncludeImages, settings.Percent, settings.GeneratePreviewThumbnails,
			settings.BackupAfterListChanged, settings.RememberDeletedContent, settings.AutoCheckDeletedContentMatches);
		try {
			(settings.CustomDatabaseFolder, settings.IncludeImages, settings.Percent, settings.GeneratePreviewThumbnails) = (dir, true, 95, false);
			(settings.BackupAfterListChanged, settings.RememberDeletedContent, settings.AutoCheckDeletedContentMatches) = (false, rememberDeleted, rememberDeleted);
			Assert.True(await ScanEngine.LoadDatabase(dir));
			DatabaseUtils.Database.Clear();
			vm.Duplicates.Clear();
			await body(vm);
		}
		finally {
			vm.Duplicates.Clear();
			vm.RebuildResultsList();
			(settings.CustomDatabaseFolder, settings.IncludeImages, settings.Percent, settings.GeneratePreviewThumbnails,
				settings.BackupAfterListChanged, settings.RememberDeletedContent, settings.AutoCheckDeletedContentMatches) = before;
			DatabaseUtils.CustomDatabaseFolder = null;
			DatabaseUtils.InvalidateDatabaseFolder();
			DatabaseUtils.Database.Clear();
			HeadlessUi.Pump();
		}
	});

	/// <summary>The same picture for all, brightened by some levels: up to 12 levels apart, two of them match.</summary>
	void Add(string name, int level, bool exists = true) {
		if (exists)
			File.WriteAllText(PathOf(name), name);
		var frame = new byte[GrayBytesUtils.GrayByteValueLength];
		new Random(1).NextBytes(frame);
		for (int i = 0; i < frame.Length; i++)
			frame[i] = (byte)(frame[i] / 2 + 32 + level);
		var entry = new FileEntry { Path = PathOf(name), FileSize = 1000 + DatabaseUtils.Database.Count, IsImage = true, invalid = false, mediaInfo = new MediaInfo() };
		entry.grayBytes[0] = frame;
		DatabaseUtils.Database.Add(entry);
	}

	/// <summary>What the button does after its questions. Needs no FFmpeg.</summary>
	static async Task<string> Compare(MainWindowVM vm) {
		vm.Duplicates.Clear();
		vm.IsReadyToCompare = false;
		vm.SyncCoreSettings();
		vm.Scanner.StartCompare();
		for (var end = DateTime.UtcNow.AddSeconds(20); !vm.IsReadyToCompare; await Task.Delay(5))
			Assert.True(DateTime.UtcNow < end, vm.Scanner.AbortReason ?? "The scan does not end.");
		return Names(vm.Duplicates);
	}

	static string Names(IEnumerable<DuplicateItemVM> files) => string.Join(' ', files.Select(d => Path.GetFileNameWithoutExtension(d.ItemInfo.Path)).Order());
	static string Checked(MainWindowVM vm) => Names(vm.Duplicates.Where(d => d.Checked));

	/// <summary>Two files that the user said are different, and new ones that could be copies of either, rather of b.</summary>
	async Task ListANewFileWithMarkedOnes(MainWindowVM vm, params string[] names) {
		Add("a", 0);
		Add("b", 10);
		Assert.Equal("a b", await Compare(vm));
		await vm.MarkGroupAsNotAMatch(vm.Duplicates[0].ItemInfo.GroupId);
		foreach (string name in names)
			Add(name, 6);
		Assert.Equal(string.Join(' ', names.Append("a").Append("b").Order()), await Compare(vm));
	}

	[Fact]
	public Task MarkedFiles_ComeBackOnlyForWhatIsNew() => Run(async vm => {
		Add("a", 0);
		Add("b", 10);
		Assert.Equal("a b", await Compare(vm));

		await vm.MarkGroupAsNotAMatch(vm.Duplicates[0].ItemInfo.GroupId);
		Assert.Empty(vm.Duplicates);
		Assert.Empty(await Compare(vm));

		Add("copy", 1);
		Assert.Equal("a copy", await Compare(vm)); // b is less like it
	});

	[Theory]
	[InlineData(nameof(MainWindowVM.CheckWhenIdenticalCommand))]
	[InlineData(nameof(MainWindowVM.CheckWhenIdenticalButSizeCommand))]
	[InlineData(nameof(MainWindowVM.CheckOldestCommand))]
	[InlineData(nameof(MainWindowVM.CheckNewestCommand))]
	[InlineData(nameof(MainWindowVM.KeepBestInGroup))]
	[InlineData(nameof(MainWindowVM.KeepHighlightedAndAdvanceCommand))]
	[InlineData(nameof(MainWindowVM.RunCustomSelection))]
	public Task CommandsThatKeepOneFile_DoNotCheckMarkedOnes(string command) => Run(async vm => {
		await ListANewFileWithMarkedOnes(vm, "copy", "copy2");
		foreach (DuplicateItemVM keep in vm.Duplicates.ToList()) {
			vm.ClearCheckedItemsCommand.Execute().Subscribe();
			keep.Checked = true; // by another command before
			// Each command prefers this one for a reason of its own, some because it is the first.
			vm.Duplicates.Remove(keep);
			vm.Duplicates.Insert(0, keep);
			foreach (DuplicateItemVM file in vm.Duplicates) {
				bool isBetter = file == keep && command != nameof(MainWindowVM.CheckWhenIdenticalCommand);
				file.ItemInfo.DateCreated = file.ItemInfo.DateModified = new DateTime(2020, 1, !isBetter ? 10 : command == nameof(MainWindowVM.CheckOldestCommand) ? 20 : 1);
				file.ItemInfo.SizeLong = isBetter ? 1 : 100;
				file.ItemInfo.FrameSizeInt = isBetter ? 200 : 100;
			}
			vm.RebuildResultsList();

			switch (command) {
			case nameof(MainWindowVM.KeepBestInGroup):
				vm.KeepBestInGroup(keep.ItemInfo.GroupId);
				break;
			case nameof(MainWindowVM.RunCustomSelection):
				vm.RunCustomSelection(new CustomSelectionData { IgnoreGroupsWithCheckedItems = false });
				break;
			case nameof(MainWindowVM.KeepHighlightedAndAdvanceCommand):
				var selection = vm.NewResultsSelectionProvider;
				vm.NewResultsSelectionProvider = () => [keep];
				vm.KeepHighlightedAndAdvanceCommand.Execute().Subscribe();
				vm.NewResultsSelectionProvider = selection;
				break;
			default:
				((ReactiveCommand<Unit, Unit>)typeof(MainWindowVM).GetProperty(command)!.GetValue(vm)!).Execute().Subscribe();
				break;
			}

			Assert.Equal(Names(vm.Duplicates.Where(d => d != keep && Names([d]).StartsWith("copy"))), Checked(vm));
		}
	});

	/// <summary>A download is checked when it was deleted before, but not when the user said that it is something else.</summary>
	[Fact]
	public Task DeletedContent_ChecksOnlyFilesThatAreNotMarked() => Run(async vm => {
		Add("deleted", 0, exists: false);
		Add("other", 10);
		Assert.Equal("deleted other", await Compare(vm));
		Assert.Equal("other", Checked(vm));
		await vm.MarkGroupAsNotAMatch(vm.Duplicates[0].ItemInfo.GroupId);

		Add("download", 5);

		Assert.Equal("deleted download other", await Compare(vm));
		Assert.Equal("download", Checked(vm));
	}, rememberDeleted: true);

	[Fact]
	public Task MarkedFiles_LeaveTheList_WhenTheNewOneIsDeleted() => Run(async vm => {
		await ListANewFileWithMarkedOnes(vm, "copy", "copy2");
		async Task Delete(string name) {
			vm.Duplicates.Single(d => Names([d]) == name).Checked = true;
			await MessageBoxes.Answer(vm.DeleteAsync(fromDisk: true, permanently: true), Yes);
		}

		await Delete("copy2");
		Assert.Equal("a b copy", Names(vm.Duplicates));
		await Delete("copy");
		Assert.Empty(vm.Duplicates);
		Assert.True(File.Exists(PathOf("a")) && File.Exists(PathOf("b")));
	});

	/// <summary>The marked files stay, too, and a link to the first of them would open the wrong picture.</summary>
	[Fact]
	public Task Links_LeadToTheFileThatIsMostLikelyTheSame() => Run(async vm => {
		await ListANewFileWithMarkedOnes(vm, "copy", "copy2");
		DuplicateItemVM a = vm.Duplicates.Single(d => Names([d]) == "a");
		vm.Duplicates.Remove(a);
		vm.Duplicates.Insert(0, a);

		foreach (var (link, target) in new[] { ("copy2", "copy"), ("copy", "b") }) {
			vm.Duplicates.Single(d => Names([d]) == link).Checked = true;
			await MessageBoxes.Answer(vm.DeleteAsync(fromDisk: false, createHardLinksInstead: true), Yes);
			Assert.Equal(target, File.ReadAllText(PathOf(link)));
		}
	});

	[Fact]
	public Task ResultsList_SaysWhichFilesAreMarked() => Run(async vm => {
		await ListANewFileWithMarkedOnes(vm, "copy");
		var window = HeadlessUi.Show(new DuplicateResultsView { DataContext = vm });
		try {
			var badges = window.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Text == "Not a match" && t.IsEffectivelyVisible).ToList();

			Assert.Equal("a b", Names(badges.Select(t => ((ResultsItemRow)t.DataContext!).Item)));
			Assert.All(badges, t => Assert.StartsWith("Marked as 'Not a match' with another file", (string)ToolTip.GetTip(t.GetVisualAncestors().OfType<Border>().First())!));
			Assert.Equal("a b", Names(vm.ResultsRows.OfType<ResultsItemRow>().Where(r => r.AccessibleName.Contains(", Not a match")).Select(r => r.Item)));

			var manager = vm.CreateBlacklistManager();
			await manager.UnmarkSelectedCommand.Execute(manager.Entries.ToList()).ToTask();
			Assert.Equal([false, false, false], vm.ResultsRows.OfType<ResultsItemRow>().Select(r => r.IsMarked));
		}
		finally {
			window.Close();
		}
	});

	/// <summary>The folder can change while the app runs. The next mark replaced all that were saved in the new one.</summary>
	[Fact]
	public Task MarksOfAnotherDatabaseFolder_AreKept() => Run(async vm => {
		await ListANewFileWithMarkedOnes(vm, "copy");
		string other = Directory.CreateDirectory(Path.Combine(dir, "other")).FullName, otherFile = Path.Combine(other, Path.GetFileName(MarksFile));
		await BlacklistStore.SaveAsync(otherFile, [[PathOf("a"), PathOf("copy")], [PathOf("x"), PathOf("y")]]);

		SettingsFile.Instance.CustomDatabaseFolder = other;
		await vm.MarkGroupAsNotAMatch(vm.Duplicates[0].ItemInfo.GroupId);

		Assert.Equal([2, 2, 3], BlacklistStore.Load(otherFile).Select(m => m.Count));
		Assert.Single(BlacklistStore.Load(MarksFile));

		// The next scan uses them, too.
		await BlacklistStore.SaveAsync(MarksFile, [[PathOf("a"), PathOf("copy")], [PathOf("b"), PathOf("copy")]]);
		SettingsFile.Instance.CustomDatabaseFolder = Path.Combine(dir, ".");
		vm.SyncCoreSettings();
		Assert.True(vm.Scanner.NotAMatch!.Differ(PathOf("b"), PathOf("copy")));
		Assert.False(vm.Scanner.NotAMatch.Differ(PathOf("a"), PathOf("b")));
	});

	/// <summary>On a drive letter that is not in use, or a share that does not exist.</summary>
	static string Offline => OperatingSystem.IsWindows()
		? $@"{Enumerable.Range('D', 23).Select(c => (char)c).First(c => DriveInfo.GetDrives().All(d => d.Name[0] != c))}:\films\offline.jpg"
		: "/mnt/vdf-no-such-drive/films/offline.jpg";

	[Theory]
	[InlineData(false, "a b,a offline")]
	[InlineData(true, "a b deleted,a deleted,a offline")] // scans still find deleted files then
	public Task Prune_RemovesOnlyWhatCannotComeBack(bool rememberDeleted, string expected) => Run(async vm => {
		foreach (string name in new[] { "a", "b" })
			File.WriteAllText(PathOf(name), name);
		List<HashSet<string>> marks = [[PathOf("a"), PathOf("b"), PathOf("deleted")], [PathOf("a"), PathOf("deleted")], [PathOf("a"), Offline]];
		int saved = 0;
		var manager = new BlacklistManagerVM(marks, () => { saved++; return Task.CompletedTask; });

		await MessageBoxes.Answer(manager.PruneMissingFilesCommand.Execute().ToTask());

		Assert.Equal(expected, string.Join(',', marks.Select(m => string.Join(' ', m.Select(Path.GetFileNameWithoutExtension).Order()))));
		Assert.Equal(rememberDeleted ? 0 : 1, saved);
		Assert.Equal(marks.Count, manager.Entries.Count);
	}, rememberDeleted);
}
