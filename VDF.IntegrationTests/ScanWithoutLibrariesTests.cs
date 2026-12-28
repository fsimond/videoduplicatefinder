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
using VDF.Core.FFTools;
using VDF.Core.FFTools.DecodeWorker;
using VDF.Core.FFTools.FFmpegNative;
using VDF.IntegrationTests.FFTools;
using VDF.IntegrationTests.Fixtures;

namespace VDF.IntegrationTests;

/// <summary>
/// The native binding is on by default, but not every FFmpeg comes with the libraries it needs. Such a
/// scan starts the FFmpeg program for every frame, says so once, and finds the same.
/// </summary>
[Collection("Ffmpeg")]
public sealed class ScanWithoutLibrariesTests(FfmpegFixture fixture) : ScanTestBase(fixture) {
	const string UsesTheProgram = "FFmpeg's libraries were not found, so this scan starts the FFmpeg program for every frame, which takes longer.";

	[SkippableTheory]
	[InlineData(true)]
	[InlineData(false)]
	public async Task Scan_UsesTheProgram(bool isolate) {
		string[] copies = MakeCopies(3);
		if (DecodeWorkerTests.FindCli() is { } cli)
			DecodeWorkerPool.ConfigureLauncher(cli); // as in the GUI, the CLI and the web app
		FFmpegHelper.TestOverrideLibrariesExist = false;

		var engine = await Scan(s => (s.UseNativeFfmpegBinding, s.IsolateNativeDecoding) = (true, isolate));

		Assert.Equal(copies, Found(engine));
		Assert.All(Marks(), mark => Assert.Equal((EntryFlags)0, mark));
		Assert.Null(FfmpegEngine.DecodeWorkers);
		Assert.Single(TakeMessages(), m => m.StartsWith(UsesTheProgram));

		string report = await engine.TestFilePairAsync(copies[0], copies[1]);
		Assert.Contains("DETECTED — these two files would be reported as duplicates", report);
	}

	/// <summary>Only the program knows these arguments, so they do nothing for most files.</summary>
	[SkippableFact]
	public async Task CustomArguments_WithTheLibraries_AreMentioned() {
		Skip.If(!Fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		const string OnlyWithTheProgram = "The custom FFmpeg arguments are only used for files that the native binding cannot read. Turn it off to use them for all files.";
		MakeCopies(2);

		await Scan(s => (s.UseNativeFfmpegBinding, s.IsolateNativeDecoding, s.CustomFFArguments) = (true, false, "-vf hflip"));
		Assert.Single(TakeMessages(), m => m == OnlyWithTheProgram);

		await Scan(s => (s.UseNativeFfmpegBinding, s.CustomFFArguments) = (false, "-vf hflip"));
		Assert.DoesNotContain(OnlyWithTheProgram, TakeMessages());
	}
}
