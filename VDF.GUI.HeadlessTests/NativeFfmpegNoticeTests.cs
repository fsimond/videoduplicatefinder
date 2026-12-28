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
// The GUI's offer for "native binding on, but FFmpeg's libraries are missing or another version"
// (startup and scan start). A scan works without them as well, only slower, so the user is asked once
// and never kept from scanning. The text is formatted from the locale files: a translation with a
// broken placeholder would throw at the user instead of telling them anything.

using System.Reactive.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using VDF.Core;
using VDF.Core.FFTools;
using VDF.Core.FFTools.FFmpegNative;
using VDF.Core.Utils;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;
using VDF.GUI.Views;
using static VDF.GUI.Data.MessageBoxButtons;

namespace VDF.GUI.HeadlessTests;

public sealed class NativeFfmpegNoticeTests : IDisposable {

	const string Folder = @"C:\Tools\VDF\bin";
	static readonly NativeLibraryMismatch Ffmpeg8 = new(62, 63, Folder);

	public NativeFfmpegNoticeTests() => FFmpegHelper.TestOverrideLibrariesExist = false;
	public void Dispose() => FFmpegHelper.TestOverrideLibrariesExist = null;

	/// <summary>FFmpeg 8's libraries as an older VDF downloaded them, spelled for this OS.</summary>
	static IEnumerable<string> Ffmpeg8Libraries() =>
		new[] { ("avcodec", 62), ("avdevice", 62), ("avfilter", 11), ("avformat", 62), ("avutil", 60), ("swresample", 6), ("swscale", 9) }
			.Select(l => OperatingSystem.IsWindows() ? $"{l.Item1}-{l.Item2}.dll"
				: OperatingSystem.IsMacOS() ? $"lib{l.Item1}.{l.Item2}.dylib"
				: $"lib{l.Item1}.so.{l.Item2}");

	[Fact]
	public Task Startup_NativeBindingNextToAnOlderFfmpeg_SaysSo() => HeadlessUi.Run(async () => {
		// The update path: native binding on, VDF's folder still holding the FFmpeg 8 an older
		// VDF downloaded. The startup check has to tell the user, not leave them to find out.
		var (window, vm) = HeadlessUi.Shell();
		string bin = Path.Combine(CoreUtils.CurrentFolder, "bin");
		Directory.CreateDirectory(bin);
		var planted = Ffmpeg8Libraries().Select(f => Path.Combine(bin, f)).Where(f => !File.Exists(f)).ToList();
		bool nativeBefore = SettingsFile.Instance.UseNativeFfmpegBinding;
		MessageBoxView? dialog = null;
		try {
			foreach (string file in planted)
				File.WriteAllBytes(file, new byte[] { 1 });
			SettingsFile.Instance.UseNativeFfmpegBinding = true;

			vm.NotifyNativeFfmpegMismatch();
			for (int i = 0; i < 200 && dialog == null; i++) {
				await Task.Delay(25);
				HeadlessUi.Pump();
				dialog = window.OwnedWindows.OfType<MessageBoxView>().FirstOrDefault();
			}

			Assert.NotNull(dialog);
			string text = string.Join("\n", dialog!.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text));
			Assert.Contains(bin, text);
			Assert.Contains("FFmpeg 8", text);
			Assert.Contains("FFmpeg 9", text);
		}
		finally {
			dialog?.Close(null);
			HeadlessUi.Pump();
			SettingsFile.Instance.UseNativeFfmpegBinding = nativeBefore;
			foreach (string file in planted)
				File.Delete(file);
		}
	});

	/// <summary>
	/// Starts a scan without a folder to scan: one that gets past FFmpeg ends with the box about that.
	/// The download does nothing here, as if it had failed.
	/// </summary>
	/// <returns>The message boxes that came up, and what the setting is afterwards.</returns>
	static async Task<(string[] Boxes, bool NativeBinding)> StartScan(MessageBoxButtons?[] answers, bool scheduled = false) {
		var (_, vm) = HeadlessUi.Shell();
		var settings = SettingsFile.Instance;
		var before = (settings.UseNativeFfmpegBinding, settings.HardwareAccelerationMode, settings.Includes);
		(settings.UseNativeFfmpegBinding, settings.HardwareAccelerationMode, settings.Includes) = (true, FFHardwareAccelerationMode.auto, new());
		(vm.IsFfmpegDownloadInProgress, vm.scheduledScanInProgress) = (true, scheduled);
		try {
			string[] boxes = await MessageBoxes.Answer(vm.StartScanCommand.Execute("FullScan").ToTask(), answers);
			return (boxes, settings.UseNativeFfmpegBinding);
		}
		finally {
			(vm.IsFfmpegDownloadInProgress, vm.scheduledScanInProgress) = (false, false);
			(settings.UseNativeFfmpegBinding, settings.HardwareAccelerationMode, settings.Includes) = before;
		}
	}

	static bool Asks(string box) => box.Contains("Download FFmpeg 9 now?");
	static bool IsAboutTheFolders(string box) => box.EndsWith(App.Lang["Message.NoScanFolders"]);
	/// <summary>False where no build is published (macOS), so that there is nothing to offer, or without FFmpeg.</summary>
	static bool CanOffer => FfmpegDownloader.GetDownloadPlans().Count > 0 && ScanEngine.FFmpegExists && ScanEngine.FFprobeExists;

	[Fact]
	public void ANewInstallation_HasItOn() => Assert.True(new SettingsFile().UseNativeFfmpegBinding);

	[Fact]
	public Task ScanStart_No_TurnsItOffAndGoesOn() => HeadlessUi.Run(async () => {
		if (!CanOffer) return;
		var (boxes, nativeBinding) = await StartScan([No, Ok]);

		Assert.True(Asks(boxes[0]), boxes[0]);
		Assert.True(IsAboutTheFolders(boxes[1]), boxes[1]);
		Assert.False(nativeBinding); // so this was the only time
	});

	[Fact]
	public Task ScanStart_ClosedOrNotDownloaded_WaitsForTheUser() => HeadlessUi.Run(async () => {
		if (!CanOffer) return;
		foreach (MessageBoxButtons? answer in new MessageBoxButtons?[] { null, Yes }) {
			var (boxes, nativeBinding) = await StartScan([answer]);

			Assert.True(Asks(Assert.Single(boxes)), boxes[0]);
			Assert.True(nativeBinding);
		}
	});

	/// <summary>Nobody is there to answer: it scans, and only the log says that this takes longer.</summary>
	[Fact]
	public Task ScheduledScan_IsNotKeptWaiting() => HeadlessUi.Run(async () => {
		if (!CanOffer) return;
		var (boxes, nativeBinding) = await StartScan([Ok], scheduled: true);

		Assert.True(IsAboutTheFolders(Assert.Single(boxes)), boxes[0]);
		Assert.True(nativeBinding);
	});

	/// <summary>Also with hardware acceleration 'auto', the default, which used to be refused with the native binding.</summary>
	[Fact]
	public Task ScanStart_WithTheLibraries_AsksNothing() => HeadlessUi.Run(async () => {
		if (!CanOffer) return;
		FFmpegHelper.TestOverrideLibrariesExist = true;

		var (boxes, nativeBinding) = await StartScan([Ok]);

		Assert.True(IsAboutTheFolders(Assert.Single(boxes)), boxes[0]);
		Assert.True(nativeBinding);
	});

	[Fact]
	public Task Offer_SaysWhatIsThereAndWhatIsNeeded() => HeadlessUi.Run(() => {
		string another = MainWindowVM.NativeFfmpegOffer(Ffmpeg8), none = MainWindowVM.NativeFfmpegOffer(null);

		Assert.Contains(Folder, another);
		Assert.Contains("are FFmpeg 8", another);
		Assert.Contains("but not the FFmpeg libraries (FFmpeg 9", none);
		foreach (string text in new[] { another, none }) {
			Assert.True(Asks(text), text);
			// The setting that "No" turns off is named exactly as the settings show it.
			Assert.Contains($"\"{App.Lang["MainWindow.Settings.UseNativeFfmpegBinding"]}\"", text);
		}
	});

	[Fact]
	public Task EveryLanguage_FormatsBothOffers() => HeadlessUi.Run(() => {
		try {
			// Every shipped locale, not a fixed list: a fixed list silently skipped each
			// language added after it was written (ru in #951).
			var languages = App.Lang.AvailableLanguages;
			Assert.Contains("zh-Hans", languages); // discovery worked, not the "en" fallback
			foreach (string lang in languages) {
				App.Lang.LoadLanguage(lang);
				foreach (NativeLibraryMismatch? found in new[] { Ffmpeg8, null }) {
					string text = MainWindowVM.NativeFfmpegOffer(found);
					Assert.True((found == null || text.Contains(Folder) && text.Contains("FFmpeg 8")) && text.Contains("FFmpeg 9") &&
						text.Contains(App.Lang["MainWindow.Settings.UseNativeFfmpegBinding"]),
						$"{lang} ({(found == null ? "none" : "another version")}) is missing a placeholder: {text}");
				}
			}
		}
		finally { App.Lang.LoadLanguage("en"); }
	});
}
