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


using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using VDF.GUI.ViewModels;
using VDF.GUI.Views;

namespace VDF.GUI.HeadlessTests;

/// <summary>
/// A stopped scan ends a moment later, once its work is saved. Until then the scanning view stays
/// and says what is going on, so that nothing can be started in between.
/// </summary>
public class StoppingScanTests {

	[Fact]
	public Task Stop_IsShownAndSaid_UntilTheScanHasEnded() => HeadlessUi.Run(() => {
		var (window, vm) = HeadlessUi.Shell();
		var view = window.GetVisualDescendants().OfType<ScanningView>().First();
		Button Named(string name) => view.GetVisualDescendants().OfType<Button>().Single(b => AutomationProperties.GetName(b) == name);
		bool Shows(string text) => view.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text && t.IsEffectivelyVisible);
		var said = new List<string>();
		void OnAnnounced(string text, bool interrupt) => said.Add(text);
		vm.Announced += OnAnnounced;
		try {
			vm.IsScanning = true;
			vm.ScanStageText = "sampling frames 3/9";
			HeadlessUi.Pump();
			Named("Stop").Focus(NavigationMethod.Tab);
			Assert.True(Named("Pause").IsEffectivelyEnabled);

			vm.IsStopping = true;
			HeadlessUi.Pump();
			vm.ScanStageText = "sampling frames 4/9"; // from a file that was being read
			HeadlessUi.Pump();

			Assert.True(Shows("Stopping…"));
			Assert.False(Shows("sampling frames 4/9"));
			Assert.False(Named("Pause").IsEffectivelyEnabled);
			Assert.Same(Named("Stop"), window.FocusManager!.GetFocusedElement());
			Assert.Equal(["Stopping…"], said);

			vm.IsScanning = false; // what the engine's event sets
			Assert.False(vm.IsStopping);
		}
		finally {
			vm.Announced -= OnAnnounced;
			vm.IsScanning = false;
			vm.ScanStageText = string.Empty;
			HeadlessUi.Pump();
		}
	});

	[Fact]
	public Task StopCommand_WaitsForTheEngine() => HeadlessUi.Run(() => {
		var vm = new MainWindowVM { IsScanning = true, IsPaused = true };

		vm.StopScanCommand.Execute().Subscribe();
		Assert.True(vm is { IsScanning: true, IsStopping: true, IsPaused: false });

		HeadlessUi.Pump(); // no scan runs here, so the engine has reported the end at once
		Assert.True(vm is { IsScanning: false, IsStopping: false });
	});
}
