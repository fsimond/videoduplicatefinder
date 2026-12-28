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

using Bunit;
using Microsoft.Extensions.DependencyInjection;
using VDF.Core;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.Web.Services;

namespace VDF.Web.Tests.Components;

/// <summary>
/// Selecting and deleting on the Results page. The commands marked files that the search or "Hide card" left
/// out, so files that nobody had looked at were deleted with the others.
/// </summary>
[Collection("WebSettingsOverride")]
public sealed class ResultsSelectionTests : BunitContext {
	readonly ScanService scan;
	readonly string dir = Directory.CreateTempSubdirectory("vdf-web-selection-").FullName;
	readonly Guid holiday = new("00000000-0000-0000-0000-000000000001"), work = new("00000000-0000-0000-0000-000000000002");

	public ResultsSelectionTests() {
		WebSettingsService.TestOverrideSettingsPath = Path.Combine(dir, "web-settings.json");
		var webSettings = new WebSettingsService();
		scan = new ScanService(webSettings);
		Services.AddSingleton(webSettings);
		Services.AddSingleton(scan);
		JSInterop.Mode = JSRuntimeMode.Loose;
		DatabaseUtils.CustomDatabaseFolder = dir;
		DatabaseUtils.InvalidateDatabaseFolder();
		DatabaseUtils.Database.Clear();
	}

	protected override void Dispose(bool disposing) {
		base.Dispose(disposing);
		scan.Dispose();
		WebSettingsService.TestOverrideSettingsPath = null;
		DatabaseUtils.CustomDatabaseFolder = null;
		DatabaseUtils.InvalidateDatabaseFolder();
		DatabaseUtils.Database.Clear();
		Directory.Delete(dir, recursive: true);
	}

	DuplicateItem Add(Guid group, string name, int quality = 1, bool onDisk = true, float similarity = 100f) {
		string path = Path.Combine(dir, name);
		if (onDisk)
			File.WriteAllText(path, name);
		var item = new DuplicateItem {
			Path = path, GroupId = group, Similarity = similarity, SizeLong = quality * 100, FrameSizeInt = quality * 1000,
			FrameSize = $"{quality}000x1", Duration = TimeSpan.FromSeconds(60), DateCreated = new DateTime(2020 + quality, 1, 1), Format = "h264",
		};
		scan.Engine.Duplicates.Add(item);
		return item;
	}

	void AddBothGroups() {
		foreach (int i in new[] { 1, 2, 3 }) {
			Add(holiday, $"holiday{i}.mp4", quality: i);
			Add(work, $"work{i}.mp4", quality: i);
		}
	}

	sealed class Page(IRenderedComponent<VDF.Web.Components.Pages.Results> page) {
		public IRenderedComponent<VDF.Web.Components.Pages.Results> Rendered => page;
		public void Search(string text) => page.Find(".search-box").Input(text);
		public void Press(string text) => page.FindAll("button").First(b => b.TextContent.Trim() == text).Click();
		public void SelectCommand(string text) {
			page.Find(".dropdown-wrap > button").Click();
			page.FindAll(".dropdown-menu button").Single(b => b.TextContent == text).Click();
		}
		public AngleSharp.Dom.IElement Card(string name) => page.FindAll(".dup-card").Single(c => c.QuerySelector(".card-filename")!.TextContent == name);
		public string[] Cards() => page.FindAll(".dup-card .card-filename").Select(c => c.TextContent).ToArray();
		public string[] Selected() => page.FindAll(".dup-card.selected .card-filename").Select(c => c.TextContent).Order().ToArray();
	}

	Page Open() => new(Render<VDF.Web.Components.Pages.Results>());

	[Theory]
	[InlineData("Lowest quality", "holiday1.mp4 holiday2.mp4")]
	[InlineData("Smallest file", "holiday1.mp4 holiday2.mp4")]
	[InlineData("Oldest (keep newest)", "holiday1.mp4 holiday2.mp4")]
	[InlineData("Newest (keep oldest)", "holiday2.mp4 holiday3.mp4")]
	[InlineData("100% equal groups", "holiday1.mp4 holiday2.mp4")]
	[InlineData("Invert selection", "holiday1.mp4 holiday2.mp4 holiday3.mp4")]
	public void SelectionCommands_OnlyTakeWhatTheSearchShows(string command, string expected) {
		AddBothGroups();
		var page = Open();
		page.Search("holiday");

		page.SelectCommand(command);
		page.Search("");

		Assert.Equal(6, page.Cards().Length);
		Assert.Equal(expected.Split(' '), page.Selected());
	}

	[Fact]
	public void HundredPercentEqual_KeepsTheBestFile_NotTheFirst() {
		Add(holiday, "first.mp4", quality: 1);
		Add(holiday, "best.mp4", quality: 3);
		Add(work, "alike1.mp4", quality: 1);
		Add(work, "alike2.mp4", quality: 2, similarity: 97f);
		var page = Open();

		page.SelectCommand("100% equal groups");

		Assert.Equal(["first.mp4"], page.Selected());
	}

	/// <summary>The one worth keeping is the file that can be read from start to end, whatever the others promise.</summary>
	[Theory]
	[InlineData("Keep Best")]
	[InlineData("Lowest quality")]
	[InlineData("Smallest file")]
	[InlineData("Oldest (keep newest)")]
	[InlineData("Newest (keep oldest)")]
	[InlineData("100% equal groups")]
	public void DamagedFiles_AreNotKeptInPlaceOfACompleteOne(string command) {
		Add(holiday, "good.mp4", quality: 2);
		foreach (int quality in new[] { 1, 3 })
			Add(holiday, $"damaged{quality}.mp4", quality).Flags = DuplicateFlags.Incomplete;
		var page = Open();

		if (command == "Keep Best")
			page.Press(command);
		else
			page.SelectCommand(command);

		Assert.Equal(["damaged1.mp4", "damaged3.mp4"], page.Selected());
	}

	/// <summary>A group can contain a file that matches only some of the others. It can be the only copy of another video.</summary>
	[Theory]
	[InlineData("Keep Best")]
	[InlineData("Lowest quality")]
	[InlineData("Smallest file")]
	[InlineData("Oldest (keep newest)")]
	[InlineData("Newest (keep oldest)")]
	[InlineData("100% equal groups")]
	public void FilesThatDoNotMatchTheKeptOne_AreNotSelected(string command) {
		for (int i = 1; i <= 3; i++)
			Add(holiday, $"holiday{i}.mp4", quality: i).NumberInGroup = i;
		scan.Duplicates.Single(d => d.NumberInGroup == 1).MatchesOnly = [2]; // it is the kept one of "keep oldest"
		var page = Open();
		page.Card("holiday1.mp4").QuerySelector(".card-check input")!.Change(true); // by the user before

		if (command == "Keep Best")
			page.Press(command);
		else
			page.SelectCommand(command);

		Assert.Equal(["holiday2.mp4"], page.Selected());
	}

	[Theory]
	[InlineData("Invert selection")]
	[InlineData("Lowest quality")]
	[InlineData("Keep Best")]
	[InlineData("group checkbox")]
	[InlineData("Select group")]
	public void HiddenCards_AreNotSelected(string command) {
		AddBothGroups();
		var page = Open();
		page.Search("holiday");
		page.Card("holiday1.mp4").QuerySelector(".card-hide")!.Click();

		switch (command) {
		case "Keep Best":
			page.Press(command);
			break;
		case "group checkbox":
			page.Rendered.Find(".group-select-all input").Change(true);
			Assert.True(page.Rendered.Find(".group-select-all input").HasAttribute("checked"));
			break;
		case "Select group":
			page.Card("holiday2.mp4").ContextMenu();
			page.Press(command);
			break;
		default:
			page.SelectCommand(command);
			break;
		}
		page.Rendered.Find(".hidden-indicator").Click();

		Assert.Equal(3, page.Cards().Length);
		Assert.NotEmpty(page.Selected());
		Assert.DoesNotContain("holiday1.mp4", page.Selected());
	}

	[Fact]
	public void Actions_OnlyTakeSelectedFilesThatAreShown() {
		AddBothGroups();
		var page = Open();
		page.SelectCommand("Lowest quality");
		Assert.Contains("4 selected", page.Rendered.Markup);

		page.Search("holiday");
		page.Card("holiday1.mp4").QuerySelector(".card-hide")!.Click();
		Assert.Contains("1 selected", page.Rendered.Markup);
		page.Press("Delete permanently");
		Assert.Contains("Permanently delete  1 file(s)?", page.Rendered.Find(".confirm-panel").TextContent);
		page.Press("Confirm");

		page.Rendered.WaitForAssertion(() => Assert.Contains("1 file(s) permanently deleted", page.Rendered.Markup), TimeSpan.FromSeconds(20));
		Assert.Equal(["holiday1.mp4", "holiday3.mp4", "work1.mp4", "work2.mp4", "work3.mp4"], Directory.GetFiles(dir, "*.mp4").Select(Path.GetFileName).Order());
		page.Search("");
		page.Rendered.Find(".hidden-indicator").Click();
		Assert.Equal(["holiday1.mp4", "work1.mp4", "work2.mp4"], page.Selected()); // still selected, not acted on

		page.Search("work");
		page.Press("Remove from list");
		page.Search("");
		Assert.Equal(["holiday1.mp4", "holiday3.mp4"], page.Cards().Order());
		Assert.True(File.Exists(Path.Combine(dir, "work1.mp4")));
	}

	[Fact]
	public void FilesThatStay_RemainSelected_AndTheReasonStaysOnThePage() {
		var last = Add(holiday, "last.mp4", quality: 1);
		var better = Add(holiday, "better.mp4", quality: 2);
		var page = Open();
		page.Card("last.mp4").Click();
		File.Delete(better.Path);

		page.Press("Delete permanently");
		page.Press("Confirm");

		page.Rendered.WaitForAssertion(() => Assert.Contains("no other copy was found", page.Rendered.Find(".error-box").TextContent), TimeSpan.FromSeconds(20));
		Assert.Equal(["last.mp4"], page.Selected());
		Assert.True(File.Exists(last.Path));

		page.Rendered.Find(".error-box button").Click();
		Assert.Empty(page.Rendered.FindAll(".error-box"));
	}

	[Fact]
	public void AFileThatIsGone_IsNotTheOneToKeep() {
		Add(holiday, "best.mp4", quality: 3, onDisk: false);
		Add(holiday, "good.mp4", quality: 2);
		Add(holiday, "bad.mp4", quality: 1);
		var page = Open();

		foreach (string command in new[] { "Lowest quality", "Smallest file", "100% equal groups" }) {
			page.SelectCommand(command);
			Assert.Equal(["bad.mp4", "best.mp4"], page.Selected());
		}
		page.Press("Keep Best");
		Assert.Equal(["bad.mp4", "best.mp4"], page.Selected());
	}

	[Fact]
	public void Keys_FollowTheOrderOfTheCards() {
		Add(holiday, "c.mp4", quality: 3);
		Add(holiday, "a.mp4", quality: 1);
		Add(holiday, "b.mp4", quality: 2);
		var page = Open();
		page.Rendered.Find(".group-sort").Change("name");
		Assert.Equal(["a.mp4", "b.mp4", "c.mp4"], page.Cards());
		page.Card("a.mp4").QuerySelector(".card-hide")!.Click();

		page.Rendered.Find(".results-toolbar").KeyDown("j");
		page.Rendered.Find(".results-toolbar").KeyDown("1");
		Assert.Equal(["b.mp4"], page.Selected());

		page.Rendered.Find(".results-toolbar").KeyDown("x");
		page.Rendered.Find(".hidden-indicator").Click();
		Assert.Equal(["b.mp4"], page.Selected()); // c is the best, a was hidden
	}
}
