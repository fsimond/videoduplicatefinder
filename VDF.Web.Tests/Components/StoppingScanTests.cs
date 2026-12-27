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
using VDF.Core.AI;
using VDF.Web.Services;

namespace VDF.Web.Tests.Components;

/// <summary>Stop while the AI components are being downloaded, before the engine has started.</summary>
[Collection("WebSettingsOverride")]
public sealed class StoppingScanTests : BunitContext {
	readonly ScanService scan;
	readonly TaskCompletionSource download = new(TaskCreationOptions.RunContinuationsAsynchronously);

	public StoppingScanTests() {
		WebSettingsService.TestOverrideSettingsPath =
			Path.Combine(Path.GetTempPath(), $"VDF.WebTests.{Guid.NewGuid():N}.json");
		AiComponents.TestAiFolder.Value = Path.Combine(Path.GetTempPath(), $"VDF.WebTests.{Guid.NewGuid():N}"); // nothing there yet
		scan = new ScanService(new WebSettingsService()) { DownloadAiComponents = _ => download.Task };
		scan.Settings.UseAiMatching = true;
		Services.AddSingleton(scan);
		Services.AddSingleton(new FFmpegSetupService(scan));
		JSInterop.Mode = JSRuntimeMode.Loose;
	}

	protected override void Dispose(bool disposing) {
		base.Dispose(disposing);
		scan.Dispose();
		AiComponents.TestAiFolder.Value = null;
		WebSettingsService.TestOverrideSettingsPath = null;
	}

	[Fact]
	public async Task Stop_IsShown_AndTheScanNeverStarts() {
		int engineEvents = 0;
		scan.Engine.ScanAborted += (_, _) => engineEvents++;
		scan.Engine.FilesEnumerated += (_, _) => engineEvents++;
		Task start = scan.StartScanAndCompare();
		var page = Render<VDF.Web.Components.Pages.Index>();
		Assert.DoesNotContain("Stopping", page.Markup);
		Assert.All(page.FindAll(".progress-section button"), b => Assert.False(b.HasAttribute("disabled")));

		page.Find(".progress-section button.danger").Click();

		Assert.Equal((ScanState.Scanning, true), (scan.State, scan.Stopping));
		page.WaitForAssertion(() => {
			Assert.Contains("Stopping and saving", page.Markup);
			Assert.All(page.FindAll(".progress-section button"), b => Assert.True(b.HasAttribute("disabled")));
		});

		download.SetResult();
		await start.WaitAsync(TimeSpan.FromSeconds(10));
		Assert.Equal((ScanState.Aborted, false), (scan.State, scan.Stopping));
		Assert.Equal(0, engineEvents);
		page.WaitForAssertion(() => Assert.Empty(page.FindAll(".progress-section")));
	}

	[Fact]
	public async Task DownloadThatFails_IsAnError_NotAStop() {
		Task start = scan.StartScanAndCompare();

		download.SetException(new TaskCanceledException("The request timed out."));
		await start.WaitAsync(TimeSpan.FromSeconds(10));

		Assert.Equal((ScanState.Error, "The request timed out."), (scan.State, scan.ErrorMessage));
	}
}
