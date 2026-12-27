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
// The Web UI's half of "native binding on, but FFmpeg's libraries are missing or another version": the
// scan page says that scans take longer than they could and offers the download, until it no longer applies.

using Bunit;
using Microsoft.Extensions.DependencyInjection;
using VDF.Core;
using VDF.Core.AI;
using VDF.Core.FFTools;
using VDF.Core.FFTools.FFmpegNative;
using VDF.Web.Services;

namespace VDF.Web.Tests.Services;

public class FFmpegSetupServiceTests {

	internal static readonly NativeLibraryMismatch Ffmpeg8 = new(62, 63, Path.Combine(Path.GetTempPath(), "old-vdf", "bin"));

	static FFmpegSetupService Setup(bool nativeBinding = true, bool librariesExist = false, NativeLibraryMismatch? mismatch = null, bool canDownload = true) {
		var setup = new FFmpegSetupService(() => nativeBinding, () => librariesExist, () => mismatch, () => canDownload);
		setup.CheckNativeBinding();
		return setup;
	}

	[Fact]
	public void AnotherFfmpeg_IsNamed_AndTheWaysOut() {
		string hint = Setup(mismatch: Ffmpeg8).NativeBindingHint!;

		Assert.Contains(Ffmpeg8.Folder, hint);
		Assert.Contains("FFmpeg 8", hint);
		Assert.Contains("Download FFmpeg 9 here", hint);
		Assert.Contains("turn off the native FFmpeg binding", hint);
		Assert.Equal("FFmpeg 9", FFmpegSetupService.NativeBindingNeeds);
	}

	[Fact]
	public void WithoutAnyLibraries_ItSaysSo() =>
		Assert.StartsWith("FFmpeg's libraries were not found. So every frame starts the FFmpeg program instead.", Setup().NativeBindingHint);

	[Fact]
	public void WhenNothingCanOrHasToBeDone_ThereIsNoHint() {
		Assert.Null(Setup(librariesExist: true).NativeBindingHint);
		Assert.Null(Setup(nativeBinding: false).NativeBindingHint);
		// Docker and macOS: nothing to download here, so only the log says that scans take longer.
		Assert.Null(Setup(canDownload: false).NativeBindingHint);
	}

	[Fact]
	public void TurningTheBindingOff_ClearsTheHint() {
		bool native = true;
		var setup = new FFmpegSetupService(() => native, () => false, () => Ffmpeg8, () => true);
		setup.CheckNativeBinding();
		int changes = 0;
		setup.StateChanged += () => changes++;

		native = false;
		setup.CheckNativeBinding();

		Assert.Null(setup.NativeBindingHint);
		Assert.Equal(1, changes);
		setup.CheckNativeBinding(); // nothing new: no re-render
		Assert.Equal(1, changes);
	}

	/// <summary>The libraries only make scans faster: when their download fails, scans go on as before.</summary>
	[Fact]
	public void FailedDownload_DoesNotKeepFromScanning_IfFfmpegIsThere() {
		var setup = Setup();
		setup.State = FFmpegSetupState.Failed;
		Assert.Equal(ScanEngine.FFmpegExists && ScanEngine.FFprobeExists, setup.IsReady);
	}
}

[Collection("WebSettingsOverride")]
public sealed class ScanPageNativeNoticeTests : BunitContext {

	readonly ScanService scan;
	readonly TaskCompletionSource download = new(TaskCreationOptions.RunContinuationsAsynchronously);

	public ScanPageNativeNoticeTests() {
		WebSettingsService.TestOverrideSettingsPath = Path.Combine(Path.GetTempPath(), $"VDF.WebTests.{Guid.NewGuid():N}.json");
		var webSettings = new WebSettingsService();
		scan = new ScanService(webSettings) { DownloadAiComponents = _ => download.Task };
		Services.AddSingleton(webSettings);
		Services.AddSingleton(scan);
		JSInterop.Mode = JSRuntimeMode.Loose;
	}

	protected override void Dispose(bool disposing) {
		base.Dispose(disposing);
		scan.Dispose();
		AiComponents.TestAiFolder.Value = null;
		WebSettingsService.TestOverrideSettingsPath = null;
	}

	IRenderedComponent<VDF.Web.Components.Pages.Index> RenderScanPage(bool nativeBinding) {
		scan.Settings.UseNativeFfmpegBinding = nativeBinding;
		Services.AddSingleton(new FFmpegSetupService(() => scan.Settings.UseNativeFfmpegBinding, () => false, () => FFmpegSetupServiceTests.Ffmpeg8, () => true));
		return Render<VDF.Web.Components.Pages.Index>();
	}

	[Fact]
	public async Task ScanPage_OffersTheDownload_ButNotDuringAScan() {
		var page = RenderScanPage(nativeBinding: true);

		var hint = page.Find(".native-hint");
		Assert.Contains("Scans could be much faster", hint.TextContent);
		Assert.Contains("FFmpeg 8", hint.TextContent);
		Assert.Equal("Download FFmpeg 9", hint.QuerySelector("button")!.TextContent);

		// The download would replace files that a scan is using. This one only gets to the AI components.
		AiComponents.TestAiFolder.Value = Path.Combine(Path.GetTempPath(), $"VDF.WebTests.{Guid.NewGuid():N}");
		scan.Settings.UseAiMatching = true;
		Task start = scan.StartScanAndCompare();
		page.WaitForAssertion(() => Assert.Empty(page.FindAll(".native-hint")));
		scan.Stop();
		download.SetResult();
		await start.WaitAsync(TimeSpan.FromSeconds(10));
		page.WaitForAssertion(() => Assert.Single(page.FindAll(".native-hint")));
	}

	[Fact]
	public void ScanPage_NativeBindingOff_NoHint() => Assert.Empty(RenderScanPage(nativeBinding: false).FindAll(".native-hint"));
}
