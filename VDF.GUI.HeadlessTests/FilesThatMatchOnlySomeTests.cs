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

using System.Text.Json;
using Avalonia.Controls;
using Avalonia.VisualTree;
using VDF.Core.Utils;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;
using VDF.GUI.Views;
using static VDF.GUI.Data.MessageBoxButtons;

namespace VDF.GUI.HeadlessTests;

/// <summary>
/// A matches B and B matches C, but A does not match C: all three are in one group. A can be the only copy of its
/// video then, although two other files are left.
/// </summary>
public sealed class FilesThatMatchOnlySomeTests : PictureScans {

	/// <summary>a and c match b, but not each other.</summary>
	async Task ListThree(MainWindowVM vm) {
		Add("a", 0);
		Add("b", 10);
		Add("c", 20);
		Assert.Equal("a b c", await Compare(vm));
	}

	static void Check(MainWindowVM vm, string names) {
		foreach (DuplicateItemVM file in vm.Duplicates)
			file.Checked = names.Split(' ').Contains(Names([file]));
	}

	string[] OnDisk => new[] { "a", "b", "c" }.Where(name => File.Exists(PathOf(name))).ToArray();

	[Theory]
	[InlineData(nameof(MainWindowVM.CheckWhenIdenticalCommand))]
	[InlineData(nameof(MainWindowVM.CheckWhenIdenticalButSizeCommand))]
	[InlineData(nameof(MainWindowVM.CheckOldestCommand))]
	[InlineData(nameof(MainWindowVM.CheckNewestCommand))]
	[InlineData(nameof(MainWindowVM.KeepBestInGroup))]
	[InlineData(nameof(MainWindowVM.KeepHighlightedAndAdvanceCommand))]
	[InlineData(nameof(MainWindowVM.RunCustomSelection))]
	public Task CommandsThatKeepOneFile_CheckOnlyWhatMatchesIt(string command) => Run(async vm => {
		await ListThree(vm);
		foreach (var (keep, expected) in new[] { ("a", "b"), ("b", "a c"), ("c", "b") }) {
			KeepOne(vm, command, vm.Duplicates.Single(d => Names([d]) == keep));
			Assert.Equal((keep, expected), (keep, Checked(vm)));
		}
	});

	[Fact]
	public Task DeletedContent_ChecksOnlyFilesThatMatchIt() => Run(async vm => {
		Add("a", 0, exists: false);
		Add("b", 10);
		Add("c", 20);

		Assert.Equal("a b c", await Compare(vm));

		Assert.Equal("b", Checked(vm));
	}, rememberDeleted: true);

	[Fact]
	public Task Links_LeadOnlyToAFileThatMatches() => Run(async vm => {
		await ListThree(vm);
		DuplicateItemVM first = vm.Duplicates.Single(d => Names([d]) == "c");
		vm.Duplicates.Remove(first);
		vm.Duplicates.Insert(0, first);

		Check(vm, "a");
		await MessageBoxes.Answer(vm.DeleteAsync(fromDisk: false, createHardLinksInstead: true), Yes);

		Assert.Equal("b", File.ReadAllText(PathOf("a")));
		Assert.Equal("b c", Names(vm.Duplicates));
	});

	[Fact]
	public Task Links_AreNotMade_WithoutAFileThatMatches() => Run(async vm => {
		await ListThree(vm);

		Check(vm, "a b");
		string[] boxes = await MessageBoxes.Answer(vm.DeleteAsync(fromDisk: false, createHardLinksInstead: true), Yes, Ok);

		Assert.Contains("Removed 1 of 2 file(s); 1 failed", boxes[1]);
		Assert.Equal(["a", "c", "c"], new[] { "a", "b", "c" }.Select(name => File.ReadAllText(PathOf(name))));
		Assert.Equal("a c", Names(vm.Duplicates)); // they do not match, but only the user can tell what to do with them
		Assert.Equal([null, "Matches 0 of 1"], vm.ResultsRows.OfType<ResultsItemRow>().Select(r => r.MatchesSomeText).Order());
	});

	/// <summary>c is still there, but a was checked because of b.</summary>
	[Fact]
	public Task WhenTheMatchingFileIsGone_TheUserIsAskedBeforeTheDeletion() => Run(async vm => {
		await ListThree(vm);
		File.Delete(PathOf("b"));
		Check(vm, "a");

		string[] boxes = await MessageBoxes.Answer(vm.DeleteAsync(fromDisk: true, permanently: true), Yes, No);
		Assert.Contains(PathOf("a"), boxes[1]);
		Assert.Equal(["a", "c"], OnDisk);

		await MessageBoxes.Answer(vm.DeleteAsync(fromDisk: true, permanently: true), Yes, Yes);
		Assert.Equal(["c"], OnDisk);
	});

	/// <summary>No command checks both. Whoever does it by hand is not asked about it.</summary>
	[Fact]
	public Task FilesThatTheUserChecked_AreDeletedWithoutAMatchThatStays() => Run(async vm => {
		await ListThree(vm);
		Check(vm, "a b");

		await MessageBoxes.Answer(vm.DeleteAsync(fromDisk: true, permanently: true), Yes);

		Assert.Equal(["c"], OnDisk);
	});

	[Fact]
	public Task ResultsList_SaysWhichFileMatchesOnlySome() => Run(async vm => {
		await ListThree(vm);
		var window = HeadlessUi.Show(new DuplicateResultsView { DataContext = vm });
		try {
			var badge = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text?.StartsWith("Matches ") == true && t.IsEffectivelyVisible);

			Assert.Equal(("Matches 1 of 2", "c"), (badge.Text, Names([((ResultsItemRow)badge.DataContext!).Item])));
			string tooltip = (string)ToolTip.GetTip(badge.GetVisualAncestors().OfType<Border>().First())!;
			Assert.StartsWith("This file matches only some of the other files", tooltip);
			Assert.EndsWith("It does not match:\n\na.jpg", tooltip.ReplaceLineEndings("\n"));
			Assert.Equal("c", Names(vm.ResultsRows.OfType<ResultsItemRow>().Where(r => r.AccessibleName.Contains(", Matches 1 of 2")).Select(r => r.Item)));
		}
		finally {
			window.Close();
		}
	});

	[Fact]
	public Task SavedResults_KnowWhichFilesMatch() => Run(async vm => {
		static string Save(MainWindowVM vm) => JsonSerializer.Serialize(new ScanResultsEnvelope { Items = vm.Duplicates.ToList() }, GuiJsonFieldsContext.Default.ScanResultsEnvelope);
		await ListThree(vm);

		var saved = JsonSerializer.Deserialize(Save(vm), GuiJsonFieldsContext.Default.ScanResultsEnvelope)!.Items.ToDictionary(d => Names([d]), d => d.ItemInfo);
		Assert.Equal([true, false, true], new[] { "ab", "ac", "bc" }.Select(pair => saved[pair[..1]].Matches(saved[pair[1..]])));

		// Most groups have nothing to say about it, and the files are large enough.
		DatabaseUtils.Database.Remove(DatabaseUtils.Database.Single(f => f.Path == PathOf("c")));
		Assert.Equal("a b", await Compare(vm));
		Assert.DoesNotContain("NumberInGroup", Save(vm));
		Assert.DoesNotContain("MatchesOnly", Save(vm));
	});
}
