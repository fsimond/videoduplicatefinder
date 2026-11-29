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

using System.Diagnostics;
using VDF.Core.FFTools;
using VDF.IntegrationTests.FFTools;
using VDF.IntegrationTests.Fixtures;

namespace VDF.IntegrationTests.Comparison;

/// <summary>
/// End to end through vdf-cli: a nine-second clip cut from a 30-second source is found by the
/// audio partial-clip pass, and stays found once a full copy of the source is added (the copy
/// and the source form a visual duplicate group first). Runs on the FFmpeg process path and on
/// the native decode workers.
/// </summary>
[Collection("Ffmpeg")]
public sealed class PartialClipCopyTests {
	readonly FfmpegFixture _fixture;

	public PartialClipCopyTests(FfmpegFixture fixture) => _fixture = fixture;

	[SkippableTheory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task ClipStaysGroupedAfterAFullCopyOfItsSourceIsAdded(bool native) {
		Skip.If(!_fixture.FfmpegCliAvailable, _fixture.FfmpegNotFoundReason);
		Skip.If(native && !_fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		string? cli = DecodeWorkerTests.FindCli();
		Skip.If(cli == null, "vdf-cli build not found next to the test project");

		string root = Path.Combine(_fixture.TempDir, "partial-copy-" + Guid.NewGuid().ToString("N"));
		string media = Directory.CreateDirectory(Path.Combine(root, "media")).FullName;
		string source = Path.Combine(media, "source.mp4");
		string clip = Path.Combine(media, "clip.mp4");
		string copy = Path.Combine(media, "source-copy.mp4");

		// Pink noise gives Chromaprint a distinctive, non-silent track.
		await RunAsync(new ProcessStartInfo(FfmpegEngine.FFmpegPath), "-v", "error",
			"-f", "lavfi", "-i", "testsrc2=size=320x240:rate=25:duration=30",
			"-f", "lavfi", "-i", "anoisesrc=color=pink:sample_rate=44100:seed=7:duration=30",
			"-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", source);
		await RunAsync(new ProcessStartInfo(FfmpegEngine.FFmpegPath), "-v", "error",
			"-ss", "12", "-t", "9", "-i", source,
			"-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", "-c:a", "aac", clip);

		string before = await ScanAsync("db-before");
		Assert.Contains("Found 1 duplicate group(s), 2 total file(s).", before);
		Assert.Contains(clip, before);

		File.Copy(source, copy);
		string after = await ScanAsync("db-after");
		Assert.Contains("Found 1 duplicate group(s), 3 total file(s).", after);
		Assert.Contains(clip, after);
		Assert.Contains(copy, after);

		// "scan" on its own fingerprints every video (no compare follows to do it), so a later
		// compare-only run finds the clip from the cache.
		await ScanAsync("db-split", "scan");
		string compared = await ScanAsync("db-split", "compare");
		Assert.Contains("Found 1 duplicate group(s), 3 total file(s).", compared);

		Task<string> ScanAsync(string dbName, string command = "scan-and-compare") {
			string db = Directory.CreateDirectory(Path.Combine(root, dbName)).FullName;
			var args = new List<string> { command, "--db", db, "--partial-clip-detection" };
			if (command != "compare") // compare reads the database only
				args.AddRange(new[] { "--include", media });
			if (native)
				args.Add("--native-ffmpeg");
			return RunAsync(new ProcessStartInfo(cli!), args.ToArray());
		}
	}

	static async Task<string> RunAsync(ProcessStartInfo start, params string[] args) {
		foreach (string arg in args)
			start.ArgumentList.Add(arg);
		start.UseShellExecute = false;
		start.CreateNoWindow = true;
		start.RedirectStandardOutput = true;
		start.RedirectStandardError = true;
		using var process = Process.Start(start)!;
		Task<string> output = process.StandardOutput.ReadToEndAsync();
		Task<string> errors = process.StandardError.ReadToEndAsync();
		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(120));
		try {
			await process.WaitForExitAsync(timeout.Token);
		}
		catch (OperationCanceledException) {
			if (!process.HasExited)
				process.Kill(entireProcessTree: true);
			throw;
		}
		Assert.True(process.ExitCode == 0, await errors);
		return await output;
	}
}
