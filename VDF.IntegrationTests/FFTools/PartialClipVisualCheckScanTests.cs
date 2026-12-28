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
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.IntegrationTests.Fixtures;

namespace VDF.IntegrationTests.FFTools;

/// <summary>
/// The sound finds a clip in a longer video, and its pictures have to confirm that. They could not when the
/// clip had black bars, was mirrored, or was cut from a fast scene at a moment that the sound tells only roughly.
/// </summary>
[Collection("Ffmpeg")]
public sealed class PartialClipVisualCheckScanTests(FfmpegFixture fixture) : ScanTestBase(fixture) {
	const string Film = "testsrc2=size=160x120:rate=20", OtherFilm = "mandelbrot=size=160x120:rate=20", FastFilm = Film + ",scroll=horizontal=0.012";
	const string Upright = "scale=68:120,pad=160:120:46:0:black", Wide = "scale=160:68,pad=160:120:0:26:black";

	/// <summary>The pictures of a film with a melody.</summary>
	string Make(string name, string film, string filter = "null", double start = 0, int seconds = 64) {
		string path = Path.Combine(Videos, name), part = FormattableString.Invariant($"start={start}:duration={seconds}");
		const string Melody = "0.4*sin(2*PI*t*(220+4*mod(pow(floor(t*2),3)+17*floor(t*2),211)))"; // two notes a second that do not repeat
		Ffmpeg("-f", "lavfi", "-i", film, "-f", "lavfi", "-i", $"aevalsrc='{Melody}':s=22050",
			"-filter_complex", $"[0:v]trim={part},setpts=PTS-STARTPTS,{filter}[v];[1:a]atrim={part},asetpts=PTS-STARTPTS[a]",
			"-map", "[v]", "-map", "[a]", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "96k", path);
		return path;
	}

	string MakeClip(string name, string film, string filter = "null", double start = 10.35) => Make(name, film, filter, start, seconds: 24);

	Task<ScanEngine> ScanForClips(bool compareFlipped = false) => Scan(s => {
		s.EnablePartialClipDetection = true;
		s.CompareHorizontallyFlipped = compareFlipped;
		s.Percent = 100f; // or the clips would be found as copies of each other
	});

	static FileEntry Entry(string path) => DatabaseUtils.Database.Single(e => e.Path == path);

	static ScanEngine.ClipCheck Check(ScanEngine engine, string source, string clip, double offset) =>
		engine.VerifyPartialClipVisually(Entry(source), Entry(clip), offset, compareFlipped: false);

	[SkippableTheory]
	[InlineData(Decoding.Process)]
	[InlineData(Decoding.Native)]
	[InlineData(Decoding.Worker)]
	public async Task ClipsWithBarsAndMirroredOnes_AreFound(Decoding decoding) {
		Use(decoding);
		string film = Make("film.mp4", Film);
		string[] withBars = [MakeClip("upright.mp4", Film, Upright), MakeClip("wide.mp4", Film, Wide)];
		string[] mirrored = [MakeClip("mirrored upright.mp4", Film, "hflip," + Upright), MakeClip("mirrored.mp4", Film, "hflip")];
		MakeClip("other.mp4", OtherFilm);
		MakeClip("other upright.mp4", OtherFilm, Upright);

		ScanEngine engine = await ScanForClips(compareFlipped: true);
		Assert.Equal([film, .. mirrored, .. withBars], Found(engine));
		Assert.Single(engine.Duplicates.Select(d => d.GroupId).Distinct());
		Assert.Equal(mirrored, engine.Duplicates.Where(d => d.Flags.HasFlag(DuplicateFlags.Flipped)).Select(d => d.Path).Order());
		Assert.All(engine.Duplicates, d => Assert.Equal(d.Path != film, d.Flags.HasFlag(DuplicateFlags.PartialClip)));

		Assert.Equal([film, .. withBars], Found(await ScanForClips()));
	}

	/// <summary>Someone else's pictures with the same song. More than half of both frames is black, and that was enough to pass.</summary>
	[SkippableFact]
	public async Task OtherPicturesBetweenTheSameBars_AreNotFound() {
		Use(Decoding.Process);
		string film = Make("film.mp4", Film, Upright), clip = MakeClip("clip.mp4", Film, Upright), other = MakeClip("other.mp4", OtherFilm, Upright);
		byte[][] frames = Array.ConvertAll([film, other], path => FfmpegEngine.GetGrayFrames(path, [12], extendedLogging: false)[0]!);
		Assert.InRange(GrayBytesUtils.PercentageDifference(frames[0], frames[1]), 0f, 0.15f);

		Assert.Equal([clip, film], Found(await ScanForClips()));
	}

	/// <summary>The sound says that these clips start at second 10 or 11. Until or since then, the pictures move on by a twelfth of their width.</summary>
	[SkippableTheory]
	[InlineData(Decoding.Process)]
	[InlineData(Decoding.Native)]
	public async Task ClipOfAFastScene_IsFound(Decoding decoding) {
		Use(decoding);
		string film = Make("film.mp4", FastFilm), clip = MakeClip("clip.mp4", FastFilm), later = MakeClip("later.mp4", FastFilm, start: 10.65), upright = MakeClip("upright.mp4", FastFilm, Upright);
		MakeClip("other.mp4", OtherFilm);
		byte[][] frames = FfmpegEngine.GetGrayFrames(film, [22, 22.35], extendedLogging: false)!;
		Assert.InRange(GrayBytesUtils.PercentageDifference(frames[0], frames[1]), 0.16f, 0.25f);

		ScanEngine engine = await ScanForClips();
		Assert.Equal([clip, film, later, upright], Found(engine));
		Assert.Equal([10, 0, 11, 10], engine.Duplicates.OrderBy(d => d.Path).Select(d => d.PartialClipOffset.TotalSeconds));
	}

	/// <summary>A second look at the sound gives offsets between two seconds, which are off by an eighth at most. That is too much here.</summary>
	[SkippableFact]
	public async Task ClipOfAnEvenFasterScene_IsRecognizedAtARoughOffset() {
		Use(Decoding.Process);
		const string VeryFastFilm = Film + ",scroll=horizontal=0.034";
		string film = Make("film.mp4", VeryFastFilm), clip = MakeClip("clip.mp4", VeryFastFilm, start: 10.4), other = MakeClip("other.mp4", OtherFilm, start: 10.4);
		ScanEngine engine = await ScanForClips();
		byte[][] frames = FfmpegEngine.GetGrayFrames(film, [22, 22.125], extendedLogging: false)!;
		Assert.InRange(GrayBytesUtils.PercentageDifference(frames[0], frames[1]), 0.16f, 0.25f);
		Assert.All([10.275, 10.4, 10.525], offset => Assert.True(Check(engine, film, clip, offset).Pass));
		Assert.All([10.275, 10.4, 10.525], offset => Assert.False(Check(engine, film, other, offset).Pass));
	}

	/// <summary>
	/// The film is dark at the moments compared first. A third of a second later, a similar scene is as bright and has
	/// most of its pixels in common, but it still shows something else.
	/// </summary>
	[SkippableFact]
	public async Task ClipOfASimilarScene_HasNoSecondChance() {
		Use(Decoding.Process);
		const string FlickeringFilm = Film + ",eq=contrast=0.45:eval=frame:brightness='-0.16*lt(mod(t+0.1,0.5),0.2)'", SimilarScene = Film + ",scroll=hpos=0.06,eq=contrast=0.45";
		string film = Make("film.mp4", FlickeringFilm), clip = MakeClip("clip.mp4", SimilarScene, start: 10);
		ScanEngine engine = await ScanForClips();
		Assert.Empty(Found(engine));

		List<double> times = ScanEngine.PartialClipVisualSampleTimes(64, 24, Entry(clip).AudioFingerprint!.Length, offsetSec: 10);
		Assert.Equal([6, 12, 18], times);
		ScanEngine.ClipCheck CheckMoment(double offset, bool mustLookAlike = false) {
			byte[][] Frames(string path, double offset) => FfmpegEngine.GetGrayFrames(path, [.. times.Select(t => t + offset)], extendedLogging: false)!;
			return ScanEngine.ComparePartialClipFrames(Frames(film, offset), Frames(clip, 0), usePHash: false, threshold: 0.85, compareFlipped: false, mustLookAlike);
		}
		Assert.True(CheckMoment(10) is { Pass: false, MayBeMomentsApart: true });
		Assert.True(CheckMoment(10 + 1 / 3d).Pass);
		Assert.False(CheckMoment(10 + 1 / 3d, mustLookAlike: true).Pass);
		Assert.False(Check(engine, film, clip, 10).Pass);
	}

	[SkippableFact]
	public async Task PairTest_TellsHowTheClipDiffers() {
		Use(Decoding.Process);
		string film = Make("film.mp4", Film), wide = MakeClip("wide.mp4", Film, Wide), mirrored = MakeClip("mirrored.mp4", Film, "hflip"), other = MakeClip("other.mp4", OtherFilm);
		ScanEngine engine = await ScanForClips(compareFlipped: true);

		string report = await engine.TestFilePairAsync(film, wide);
		Assert.Matches("Visual confirmation at the matched offset, without the black bars: 9[0-9.]+% — required: at least 85%", report);
		Assert.Contains("(offset 10.0s).", report);
		Assert.Contains("\nDETECTED", report.Replace("\r", ""));

		report = await engine.TestFilePairAsync(film, mirrored);
		Assert.Matches("Visual confirmation at the matched offset, mirrored: 9[0-9.]+% — required: at least 85%", report);
		Assert.Contains("(offset 10.0s, mirrored).", report);
		Assert.Contains("\nDETECTED", report.Replace("\r", ""));

		engine.Settings.CompareHorizontallyFlipped = false;
		report = await engine.TestFilePairAsync(film, mirrored);
		Assert.Matches("Visual confirmation at the matched offset: [67][0-9.]+% — required: at least 85%", report);
		Assert.Contains("The shorter video is mirrored. That is only recognized when 'Compare horizontally flipped' is on.", report);
		Assert.Contains("- Turn on 'Compare horizontally flipped'.", report);
		Assert.Contains("NOT DETECTED", report);

		report = await engine.TestFilePairAsync(film, other);
		Assert.Contains("FAIL — the audio matches but the frames at the matched offset are not similar enough", report);
		Assert.Contains("- Lower the partial clip visual similarity threshold", report);
		Assert.DoesNotContain("mirrored", report);
	}

	/// <summary>Pale pictures are similar enough whichever way round they are. The pair test has to say the same as a scan.</summary>
	[SkippableTheory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task MirroredClipThatPassesAnyway_IsFoundWhateverTheSetting(bool compareFlipped) {
		Use(Decoding.Process);
		const string PaleFilm = Film + ",eq=contrast=0.3";
		string clip = MakeClip("clip.mp4", PaleFilm, "hflip", start: 10), film = Make("film.mp4", PaleFilm);
		ScanEngine engine = await ScanForClips(compareFlipped);
		Assert.Equal([clip, film], Found(engine));
		Assert.Equal(compareFlipped, engine.Duplicates.Single(d => d.Path == clip).Flags.HasFlag(DuplicateFlags.Flipped));

		string report = await engine.TestFilePairAsync(film, clip);
		Assert.Matches($"Visual confirmation at the matched offset{(compareFlipped ? ", mirrored: 9" : ": 8")}[0-9.]+%", report);
		Assert.Contains("\nDETECTED", report.Replace("\r", ""));
	}
}
