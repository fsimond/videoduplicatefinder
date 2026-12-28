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
using Avalonia.Controls;
using Avalonia.VisualTree;
using VDF.Core;
using VDF.Core.Utils;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;
using VDF.GUI.Views;
using static VDF.GUI.Data.MessageBoxButtons;

namespace VDF.GUI.HeadlessTests;

/// <summary>What the user marked as "not a match" stays that way when another file joins the group.</summary>
public sealed class NotAMatchTests : PictureScans {
	string MarksFile => Path.Combine(dir, "BlacklistedGroups.json");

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
			KeepOne(vm, command, keep);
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
