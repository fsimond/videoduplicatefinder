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
using VDF.Core;
using VDF.Core.FFTools;
using VDF.Core.FFTools.DecodeWorker;
using VDF.Core.Utils;
using VDF.IntegrationTests.Fixtures;

namespace VDF.IntegrationTests.FFTools;

/// <summary>Scans of real copies with black bars, whose edges are blurred and whose black is not quite black after encoding.</summary>
[Collection("Ffmpeg")]
public sealed class BlackBarsScanTests(FfmpegFixture fixture) : ScanTestBase(fixture) {
	public enum Decoding { Process, Native, Worker }

	Decoding _decoding;

	void Use(Decoding decoding) {
		Skip.If(!Fixture.FfmpegCliAvailable, Fixture.FfmpegNotFoundReason);
		Skip.If(decoding != Decoding.Process && !Fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		if (decoding == Decoding.Worker) {
			string? cli = DecodeWorkerTests.FindCli();
			Skip.If(cli == null, "vdf-cli build not found next to the test project");
			DecodeWorkerPool.ConfigureLauncher(cli);
		}
		_decoding = decoding;
	}

	Task<ScanEngine> ScanAll(Action<Settings>? configure = null) => Scan(s => {
		s.ThumbnailCount = 3;
		(s.UseNativeFfmpegBinding, s.IsolateNativeDecoding) = (_decoding != Decoding.Process, _decoding == Decoding.Worker);
		configure?.Invoke(s);
	});

	void Ffmpeg(params string[] arguments) {
		var psi = new ProcessStartInfo(FfmpegEngine.FFmpegPath) { RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
		foreach (string arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-y" }.Concat(arguments))
			psi.ArgumentList.Add(arg);
		using var process = Process.Start(psi)!;
		string error = process.StandardError.ReadToEnd();
		process.WaitForExit();
		Assert.True(process.ExitCode == 0, error);
	}

	const string Wide = "scale=320:134,pad=320:180:0:23:black", Old = "scale=240:180,pad=320:180:40:0:black", Upright = "scale=100:180,pad=320:180:110:0:black";

	/// <summary>Eight seconds of soft shapes that move. Another <paramref name="film"/> has other shapes.</summary>
	string Make(string name, int film, string filter = "null", int brightness = 125, int contrast = 40, string? moment = null) {
		string path = Path.Combine(Videos, name);
		string Wave(double x, double y, double speed) => FormattableString.Invariant($"{contrast}*sin(6.2832*({x}*X/W+{y}*Y/H)+{speed}*T+{film})");
		string shapes = film == 1 ? $"{Wave(1.3, 0.7, 1)}+{Wave(0.6, -1.4, 2.1)}+{Wave(-0.4, 0.5, 0.6)}" : $"{Wave(0.3, 1.6, 1.4)}+{Wave(1.7, -0.2, 0.7)}+{Wave(0.5, 0.6, 1.9)}";
		Ffmpeg(["-f", "lavfi", "-i", $"color=c=gray:s=160x90:r=10:d=8,geq=lum='clip({brightness}+{shapes},16,235)':cb=128:cr=128,scale=320:180", "-vf", filter,
			.. moment != null ? (string[])["-ss", moment, "-frames:v", "1", "-pix_fmt", "yuvj420p"] : ["-c:v", "libx264", "-preset", "veryfast", "-crf", "26", "-pix_fmt", "yuv420p"], path]);
		return path;
	}

	[SkippableTheory]
	[InlineData(Decoding.Process)]
	[InlineData(Decoding.Native)]
	[InlineData(Decoding.Worker)]
	public async Task CopiesWithBars_AreFound(Decoding decoding) {
		Use(decoding);
		string[] copies = [Make("clean.mp4", 1), Make("old.mp4", 1, Old), Make("upright.mp4", 1, Upright), Make("wide.mp4", 1, Wide)];
		Make("other clean.mp4", 2);
		Make("other upright.mp4", 3, Upright);

		var engine = await ScanAll();

		Assert.Equal(copies, Found(engine));
		Assert.Single(engine.Duplicates.Select(d => d.GroupId).Distinct());
		Assert.All(engine.Duplicates, d => Assert.InRange(d.Similarity, 96f, 100f));
	}

	[SkippableFact]
	public async Task ImagesWithBars_AreFound() {
		Use(Decoding.Process);
		string[] copies = [Make("clean.jpg", 1, moment: "2"), Make("night upright.jpg", 3, Upright, brightness: 45, contrast: 18, moment: "2"),
			Make("night.jpg", 3, brightness: 45, contrast: 18, moment: "2"), Make("old.jpg", 1, Old, moment: "2")];
		Make("other.jpg", 2, Old, moment: "2");

		var engine = await ScanAll(s => s.IncludeImages = true);

		Assert.Equal(copies, Found(engine));
		Assert.Equal(2, engine.Duplicates.Select(d => d.GroupId).Distinct().Count());
	}

	/// <summary>
	/// With its bars, more than 80% of this video is black. Earlier versions left it out of every scan. Their
	/// mark stays in the database until the next scan, which then needs the file no more: its frames are stored.
	/// </summary>
	[SkippableFact]
	public async Task DimVideoWithLargeBars_IsNotTooDark() {
		Use(Decoding.Process);
		string[] copies = [Make("clean.mp4", 1, brightness: 45, contrast: 18), Make("upright.mp4", 1, Upright, brightness: 45, contrast: 18)];

		Assert.Equal(copies, Found(await ScanAll()));
		FileEntry upright = DatabaseUtils.Database.Single(e => e.Path == copies[1]);
		Assert.All(upright.grayBytes.Values, gray => Assert.False(GrayBytesUtils.VerifyGrayScaleValues(gray!)));

		upright.Flags.Set(EntryFlags.TooDark);
		DatabaseUtils.SaveDatabase();
		Assert.Equal(copies, Found(await ScanAll()));
		Assert.All(DatabaseUtils.Database, e => Assert.False(e.IsTooDark));
	}

	[SkippableFact]
	public async Task PairTest_TellsWhatTheBarsMean() {
		Use(Decoding.Process);
		string clean = Make("clean.mp4", 1), wide = Make("wide.mp4", 1, Wide), upright = Make("upright.mp4", 1, Upright), other = Make("other.mp4", 2), otherUpright = Make("other upright.mp4", 2, Upright);
		string dimUpright = Make("dim upright.mp4", 2, Upright, brightness: 45, contrast: 18), logo = Make("logo.jpg", 1, "scale=100:60,pad=320:180:110:60:black", moment: "2");
		var engine = await ScanAll(s => s.IncludeImages = true);

		foreach (var (usePHash, percent, expected) in ((bool, float, string)[])[(true, 80f, "[89][0-9]"), (false, 96f, "9[6-9]")]) {
			(engine.Settings.UsePHashing, engine.Settings.Percent) = (usePHash, percent);
			string copies = await engine.TestFilePairAsync(clean, wide);
			Assert.Matches($"Similarity: [5-8][0-9]\\.[0-9]+% — required: at least {percent}%", copies);
			Assert.Matches("Black bars: A: none; B: 1[23]% above, 1[23]% below", copies);
			Assert.Matches($"Similarity of the pictures without the bars: {expected}\\.[0-9]+%", copies);
			Assert.Contains("DETECTED — these two files would be reported as duplicates", copies);
			Assert.DoesNotContain("NOT DETECTED", copies);
		}
		engine.Settings.Percent = 99.9f;
		string report = await engine.TestFilePairAsync(clean, wide);
		Assert.Matches("Visual similarity is 9[6-9]\\.[0-9]+% but at least 99.9% is required", report);
		engine.Settings.Percent = 96f;

		report = await engine.TestFilePairAsync(clean, other);
		Assert.Contains("Black bars: none in either file", report);
		Assert.Contains("NOT DETECTED", report);

		// Two thirds of both frames are the same bars. They do not count.
		report = await engine.TestFilePairAsync(upright, otherUpright);
		Assert.Matches("Similarity: [67][0-9]\\.[0-9]+% — required", report);
		Assert.Contains("NOT DETECTED", report);

		report = await engine.TestFilePairAsync(wide, dimUpright);
		Assert.Matches("Black bars: A: 1[23]% above, 1[23]% below; B: 3[45]% left, 3[45]% right", report);
		Assert.Contains("The pictures inside the bars have little in common, so they are not compared any further.", report);
		Assert.Contains("FAIL — with their black bars, the frames are nearly black.", report);
		Assert.Contains("NOT DETECTED", report);

		Assert.True(DatabaseUtils.Database.Single(e => e.Path == logo).IsTooDark);
		report = await engine.TestFilePairAsync(logo, clean);
		Assert.Contains("a previous scan marked this image as too dark", report);
	}
}
