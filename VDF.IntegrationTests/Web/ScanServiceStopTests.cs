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
using VDF.IntegrationTests.Fixtures;
using VDF.Web.Services;

namespace VDF.IntegrationTests.Web;

/// <summary>The web app offers Start again only once a stopped scan has really ended.</summary>
[Collection("Ffmpeg")]
public sealed class ScanServiceStopTests : ScanTestBase {
	readonly string _settingsPath = Path.Combine(Path.GetTempPath(), $"VDF.WebStopTests.{Guid.NewGuid():N}.json");
	readonly ScanService _scan;

	public ScanServiceStopTests(FfmpegFixture fixture) : base(fixture) {
		WebSettingsService.TestOverrideSettingsPath = _settingsPath; // never the settings file of whoever runs the tests
		_scan = new ScanService(new WebSettingsService());
		Configure(_scan.Settings);
	}

	public override void Dispose() {
		_scan.Dispose();
		WebSettingsService.TestOverrideSettingsPath = null;
		try { File.Delete(_settingsPath); } catch { /* best effort */ }
		base.Dispose();
	}

	async Task<ScanState> End() {
		var ended = new TaskCompletionSource<ScanState>(TaskCreationOptions.RunContinuationsAsynchronously);
		void Check() {
			if (_scan.State is not (ScanState.Scanning or ScanState.Comparing)) ended.TrySetResult(_scan.State);
		}
		_scan.StateChanged += Check;
		Check();
		try {
			return await ended.Task.WaitAsync(TimeSpan.FromSeconds(60));
		}
		finally {
			_scan.StateChanged -= Check;
		}
	}

	[SkippableFact]
	public async Task Stop_LastsUntilTheScanHasEnded_AndTheNextOneIsComplete() {
		string[] copies = MakeCopies(4);
		var whileStopping = new List<(ScanState, bool)>();
		void StopOnce(object? sender, EventArgs e) {
			_scan.Engine.FilesEnumerated -= StopOnce;
			_scan.Stop();
			whileStopping.Add((_scan.State, _scan.Stopping)); // the scan cannot end before this returns
			_scan.StartScanAndCompare().Wait(); // refused
			whileStopping.Add((_scan.State, _scan.Stopping));
		}
		_scan.Engine.FilesEnumerated += StopOnce;

		await _scan.StartScanAndCompare();
		Assert.Equal(ScanState.Aborted, await End());
		Assert.Equal([(ScanState.Scanning, true), (ScanState.Scanning, true)], whileStopping);
		Assert.False(_scan.Stopping);

		await _scan.StartScanAndCompare();
		Assert.Equal(ScanState.Done, await End());
		Assert.Equal(copies, _scan.Duplicates.Select(d => d.Path).Order());

		_scan.Stop(); // nothing to stop: the results stay
		Assert.Equal((ScanState.Done, false), (_scan.State, _scan.Stopping));
	}
}
