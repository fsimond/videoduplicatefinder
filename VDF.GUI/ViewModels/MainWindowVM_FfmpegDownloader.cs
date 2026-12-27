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

using System.Globalization;
using System.Net.Http;
using System.Reactive;
using System.Runtime.InteropServices;
using System.Threading;
using ReactiveUI;
using VDF.Core;
using VDF.Core.FFTools;
using VDF.Core.FFTools.FFmpegNative;
using VDF.Core.Utils;
using VDF.GUI.Data;
using VDF.GUI.Views;

namespace VDF.GUI.ViewModels {
	// Thin UI shell over Core's FfmpegDownloader: busy-overlay progress text and the
	// localized install/troubleshooting messages. The download/verify/extract/install
	// logic lives in VDF.Core.FFTools.FfmpegDownloader, shared with the Web UI.
	public partial class MainWindowVM : ReactiveObject {
		public bool IsFfmpegDownloadInProgress {
			get;
			set => this.RaiseAndSetIfChanged(ref field, value);
		}

		public ReactiveCommand<Unit, Unit> DownloadSharedFfmpegCommand => ReactiveCommand.CreateFromTask(async () => {
			await DownloadSharedFfmpegAsync();
		});

		/// <summary>
		/// Startup, once per session: native binding on, but the FFmpeg in VDF's own folder is another
		/// version (typically the FFmpeg 8 an older VDF downloaded). Said right away, so nobody wonders
		/// later why scans take longer. Any other FFmpeg is only asked about when a scan starts.
		/// </summary>
		public async void NotifyNativeFfmpegMismatch() {
			if (!SettingsFile.Instance.UseNativeFfmpegBinding) return;
			NativeLibraryMismatch? mismatch = await Task.Run(NativeLibraryVersions.FindMismatch);
			if (mismatch?.Folder.StartsWith(CoreUtils.CurrentFolder, StringComparison.OrdinalIgnoreCase) != true) return;
			Logger.Instance.Warn(FFmpegHelper.DescribeMismatch(mismatch));
			// Startup fires before the window is shown; a dialog with a non-visible owner throws.
			while (ApplicationHelpers.MainWindow?.IsVisible != true)
				await Task.Delay(200);
			await OfferNativeFfmpegAsync();
		}

		/// <summary>
		/// Native binding on, but FFmpeg's libraries are missing or another version: says so and offers
		/// the matching download. A scan works without them as well, only slower, so "No" turns the
		/// setting off and VDF does not ask again.
		/// </summary>
		/// <returns>False when a scan should wait: the dialog was closed without an answer, or the
		/// download did not work out.</returns>
		async Task<bool> OfferNativeFfmpegAsync() {
			// Nothing to offer (macOS), or nobody there to answer: the scan's log says that it takes longer.
			if (!SettingsFile.Instance.UseNativeFfmpegBinding || ScanEngine.NativeFFmpegExists ||
				scheduledScanInProgress || FfmpegDownloader.GetDownloadPlans().Count == 0)
				return true;
			switch (await MessageBoxService.Show(NativeFfmpegOffer(NativeLibraryVersions.FindMismatch()), MessageBoxButtons.Yes | MessageBoxButtons.No)) {
			case MessageBoxButtons.Yes:
				await DownloadSharedFfmpegAsync();
				return ScanEngine.NativeFFmpegExists;
			case MessageBoxButtons.No:
				SettingsFile.Instance.UseNativeFfmpegBinding = false;
				return true;
			default:
				return false;
			}
		}

		/// <param name="mismatch">The other version that was found, null when there are no libraries at all.</param>
		internal static string NativeFfmpegOffer(NativeLibraryMismatch? mismatch) {
			string setting = App.Lang["MainWindow.Settings.UseNativeFfmpegBinding"];
			return mismatch == null
				? string.Format(CultureInfo.CurrentCulture, App.Lang["Message.NativeFfmpegLibrariesDownload"], NativeLibraryVersions.Needed, setting)
				: string.Format(CultureInfo.CurrentCulture, App.Lang["Message.NativeFfmpegVersionMismatchDownload"], mismatch.Folder, mismatch.Found, mismatch.Needed, setting);
		}

		async Task DownloadSharedFfmpegAsync() {
			if (IsFfmpegDownloadInProgress) return;
			IsFfmpegDownloadInProgress = true;
			IsBusy = true;
			IsBusyOverlayText = App.Lang["Message.FfmpegDownloadPreparing"];
			string? errorMessage = null;
			string? targetFolder = null;
			CancellationToken cancelToken = BeginCancelableBusyOperation();

			try {
				var progress = new Progress<FfmpegDownloadProgress>(p => IsBusyOverlayText = p.Phase switch {
					FfmpegDownloadPhase.Verifying => App.Lang["Message.FfmpegDownloadVerifying"],
					FfmpegDownloadPhase.Extracting => App.Lang["Message.FfmpegDownloadExtracting"],
					_ => string.Format(
						CultureInfo.InvariantCulture,
						App.Lang["Message.FfmpegDownloadProgress"],
						p.DisplayName,
						Math.Round(p.BytesTotal > 0 ? p.BytesDone / (double)p.BytesTotal!.Value * 100 : 0, 1),
						DownloadUtils.FormatBytes(p.BytesDone),
						DownloadUtils.FormatBytes(p.BytesTotal)),
				});
				targetFolder = await FfmpegDownloader.DownloadAndInstallAsync(progress, cancelToken);
			}
			catch (OperationCanceledException) {
				// User pressed the overlay's Cancel button — the finally below restores
				// the idle state; returning skips the install-instructions message box.
				return;
			}
			catch (PlatformNotSupportedException) {
				errorMessage = App.Lang["Message.FfmpegDownloadUnsupported"];
			}
			catch (HttpRequestException ex) {
				errorMessage = string.Format(CultureInfo.InvariantCulture, App.Lang["Message.FfmpegDownloadFailed"], ex.Message);
			}
			catch (IOException ex) {
				errorMessage = string.Format(CultureInfo.InvariantCulture, App.Lang["Message.FfmpegDownloadIoFailed"], ex.Message);
			}
			catch (UnauthorizedAccessException ex) {
				errorMessage = string.Format(CultureInfo.InvariantCulture, App.Lang["Message.FfmpegDownloadAccessFailed"], ex.Message);
			}
			catch (Exception ex) {
				errorMessage = string.Format(CultureInfo.InvariantCulture, App.Lang["Message.FfmpegDownloadFailed"], ex.Message);
			}
			finally {
				EndCancelableBusyOperation();
				IsBusy = false;
				IsBusyOverlayText = string.Empty;
				IsFfmpegDownloadInProgress = false;
			}

			bool ffmpegFound = FFToolsUtils.GetPath(FFToolsUtils.FFTool.FFmpeg) != null;
			bool ffprobeFound = FFToolsUtils.GetPath(FFToolsUtils.FFTool.FFProbe) != null;
			await MessageBoxService.Show(BuildFfmpegInstallInstructions(ffmpegFound, ffprobeFound, targetFolder, errorMessage));
		}

		static string BuildFfmpegInstallInstructions(bool ffmpegFound, bool ffprobeFound, string? targetFolder, string? errorMessage) {
			var sb = new System.Text.StringBuilder();
			if (!string.IsNullOrWhiteSpace(errorMessage)) {
				sb.AppendLine(errorMessage);
				sb.AppendLine();
			}

			if (ffmpegFound && ffprobeFound) {
				// Everything is in place — the manual install/restart instructions below
				// would only contradict the success (the scan continues right away).
				sb.AppendLine(App.Lang["Message.FfmpegDownloadVerified"]);
				if (!string.IsNullOrWhiteSpace(targetFolder)) {
					sb.AppendLine();
					sb.AppendLine(string.Format(CultureInfo.InvariantCulture, App.Lang["Message.FfmpegDownloadTargetFolder"], targetFolder));
				}
				return sb.ToString();
			}

			sb.AppendLine(App.Lang["Message.FfmpegDownloadMissing"]);

			if (!string.IsNullOrWhiteSpace(targetFolder)) {
				sb.AppendLine();
				sb.AppendLine(string.Format(CultureInfo.InvariantCulture, App.Lang["Message.FfmpegDownloadTargetFolder"], targetFolder));
			}

			sb.AppendLine();

			if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
				sb.AppendLine(App.Lang["Message.FfmpegDownloadWindowsInfo"]);
				sb.AppendLine();
				sb.AppendLine(App.Lang["Message.FfmpegDownloadWindowsRestart"]);
				return sb.ToString();
			}

			sb.AppendLine(App.Lang["Message.FfmpegDownloadStopApp"]);
			sb.AppendLine();

			if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX)) {
				sb.AppendLine(App.Lang["Message.FfmpegDownloadMacHeader"]);
				sb.AppendLine(App.Lang["Message.FfmpegDownloadMacBrew"]);
				sb.AppendLine(App.Lang["Message.FfmpegDownloadMacPorts"]);
				return sb.ToString();
			}

			if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) {
				sb.AppendLine(App.Lang["Message.FfmpegDownloadLinuxHeader"]);
				sb.AppendLine(App.Lang["Message.FfmpegDownloadLinuxDeb"]);
				sb.AppendLine(App.Lang["Message.FfmpegDownloadLinuxFedora"]);
				sb.AppendLine(App.Lang["Message.FfmpegDownloadLinuxArch"]);
				sb.AppendLine(App.Lang["Message.FfmpegDownloadLinuxSuse"]);
				return sb.ToString();
			}

			sb.AppendLine(App.Lang["Message.FfmpegDownloadUnsupported"]);
			return sb.ToString();
		}
	}
}
