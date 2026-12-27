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


using VDF.CLI.Commands;
using VDF.Core;
using VDF.Core.Utils;

namespace VDF.CLI.Tests.Commands;

/// <summary>
/// Ctrl+C ends vdf-cli. It must not do so before the scan has saved the files it has finished,
/// which is what ScanAborted reports.
/// </summary>
[Collection("DatabaseUtils")]
public sealed class ScanRunnerCancelTests : IDisposable {
	readonly string dir = Directory.CreateTempSubdirectory("vdf-cli-cancel").FullName;
	readonly CancellationTokenSource cancel = new();
	readonly ScanEngine engine = new();
	int listed, aborted;

	public ScanRunnerCancelTests() {
		engine.Settings.CustomDatabaseFolder = Directory.CreateDirectory(Path.Combine(dir, "db")).FullName;
		engine.Settings.IncludeList.Add(Directory.CreateDirectory(Path.Combine(dir, "videos")).FullName);
		engine.FilesEnumerated += (_, _) => listed++;
		engine.ScanAborted += (_, _) => aborted++;
	}

	public void Dispose() {
		cancel.Dispose();
		DatabaseUtils.Database.Clear();
		DatabaseUtils.CustomDatabaseFolder = null;
		DatabaseUtils.InvalidateDatabaseFolder();
		try { Directory.Delete(dir, true); } catch { /* best effort */ }
	}

	[Fact]
	public async Task Cancel_WaitsForTheScanToEnd() {
		engine.FilesEnumerated += (_, _) => {
			cancel.Cancel();
			Thread.Sleep(500); // the scan cannot end before this returns
		};

		// Without FFmpeg on this computer the scan ends on its own before it lists files.
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ScanRunner.RunSearchAsync(engine, cancel.Token));

		Assert.Equal(1, aborted);
	}

	[Fact]
	public async Task CanceledBefore_StartsNothing() {
		cancel.Cancel();

		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ScanRunner.RunSearchAsync(engine, cancel.Token));
		await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ScanRunner.RunCompareAsync(engine, cancel.Token));

		Assert.Equal((0, 0), (listed, aborted));
	}
}
