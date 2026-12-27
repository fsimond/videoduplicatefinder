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

namespace VDF.IntegrationTests;

/// <summary>
/// The notes about the files being read tell the next scan which of them crashed VDF. Only native
/// decoding inside VDF can do that. With the FFmpeg process the notes blamed healthy files whenever
/// VDF was killed or the computer lost power in the middle of a scan.
/// </summary>
[Collection("Ffmpeg")]
public sealed class ScanCrashNotesTests(FfmpegFixture fixture) : ScanTestBase(fixture) {
	IEnumerable<string> Notes() => Directory.EnumerateFiles(DatabaseFolder, "scan-inflight-*.txt")
		.Select(File.ReadAllText).Where(text => text.Length > 0);

	[SkippableFact]
	public async Task FfmpegProcess_LeavesNoNotes() {
		MakeCopies(4);
		var engine = new ScanEngine();
		Configure(engine.Settings);
		engine.Settings.CustomFFArguments = Slowed(20);
		var listed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		engine.FilesEnumerated += (_, _) => listed.TrySetResult();
		engine.ScanAborted += (_, _) => aborted.TrySetResult();

		engine.StartSearch();
		await listed.Task.WaitAsync(TimeSpan.FromSeconds(60));
		await Task.Delay(1_000); // four files are being read now
		var notes = Notes().ToList();
		engine.Stop();
		await aborted.Task.WaitAsync(TimeSpan.FromSeconds(60));

		Assert.Empty(notes);
	}

	[SkippableTheory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task NoteOfAKilledScan_CountsOnlyIfTheFileCanCrashVdf(bool nativeInsideVdf) {
		Skip.If(nativeInsideVdf && !Fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		string[] copies = MakeCopies(3);
		await Scan();
		File.WriteAllText(Path.Combine(DatabaseFolder, "scan-inflight-7.txt"), $"sampling|{copies[0]}");

		var engine = await Scan(s => (s.UseNativeFfmpegBinding, s.IsolateNativeDecoding) = (nativeInsideVdf, false));

		Assert.Equal(nativeInsideVdf ? copies[1..] : copies, Found(engine));
		Assert.Empty(Notes());
	}
}
