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

using System.Buffers.Binary;
using System.Diagnostics;
using VDF.Core;
using VDF.Core.AI;
using VDF.Core.FFTools;
using VDF.Core.FFTools.DecodeWorker;
using VDF.Core.Utils;
using VDF.Core.ViewModels;
using VDF.IntegrationTests.Fixtures;

namespace VDF.IntegrationTests.FFTools;

/// <summary>
/// Copies that cannot be read in places: a download that broke off, one that lacks a piece in the middle, a
/// picture that ends before the sound does. One frame that could not be read excluded such a file from every
/// scan, so that more sampled frames found fewer damaged copies.
/// </summary>
[Collection("Ffmpeg")]
public sealed class DamagedVideoTests(FfmpegFixture fixture) : ScanTestBase(fixture) {
	public enum Decoding { Process, Native, Worker }

	const EntryFlags None = 0;
	const EntryFlags Failed = EntryFlags.SamplingFailed | EntryFlags.ThumbnailError;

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

	Task<ScanEngine> ScanBy(int frames, Action<Settings>? configure = null) => Scan(s => {
		s.ThumbnailCount = frames;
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

	string PathOf(string name) => Path.Combine(Videos, name);

	/// <summary>Eight seconds of moving stripes. Three frames are sampled at 2, 4 and 6 s. The index is at the start of the file.</summary>
	string MakeGood(string brightness = "128+110*sin(6.2832*(3*X/W+0.7*T))") {
		string path = PathOf("good.mp4");
		Ffmpeg("-f", "lavfi", "-i", $"color=c=gray:s=160x90:r=50:d=8,geq=lum='{brightness}':cb=128:cr=128",
			"-f", "lavfi", "-i", "sine=duration=8",
			"-c:v", "libx264", "-preset", "ultrafast", "-crf", "18", "-g", "50", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", "-movflags", "+faststart", path);
		return path;
	}

	/// <summary>The first part of the good copy.</summary>
	string MakeCutOff(double share, string name = "cut.mp4") {
		byte[] good = File.ReadAllBytes(PathOf("good.mp4"));
		File.WriteAllBytes(PathOf(name), good[..(int)(good.Length * share)]);
		return PathOf(name);
	}

	/// <summary>
	/// The good copy with nothing but zeros from 3 to 5.6 s, as a download leaves the parts it is still waiting for.
	/// In place of a shorter piece, FFmpeg shows the next picture it can read. The program of FFmpeg 7.1 does so
	/// whatever the length, so without native decoding the index points behind the end of the file for that time.
	/// </summary>
	string MakeWithHole() {
		byte[] file = File.ReadAllBytes(PathOf("good.mp4"));
		if (_decoding == Decoding.Process) {
			Span<byte> index = file.AsSpan(file.AsSpan().IndexOf("stco"u8) + 8); // of the picture, the first track
			int parts = BinaryPrimitives.ReadInt32BigEndian(index);
			for (int i = (int)(parts * 0.38); i < parts * 0.7; i++)
				BinaryPrimitives.WriteInt32BigEndian(index[(4 + 4 * i)..], int.MaxValue);
		}
		else
			Array.Clear(file, (int)(file.Length * 0.38), (int)(file.Length * 0.32));
		File.WriteAllBytes(PathOf("hole.mp4"), file);
		return PathOf("hole.mp4");
	}

	/// <summary>A picture of 5 s with the 8 s of sound.</summary>
	string MakeWithShortPicture() {
		string picture = Path.Combine(DatabaseFolder, "picture.mp4");
		Ffmpeg("-i", PathOf("good.mp4"), "-t", "5", "-an", "-c", "copy", picture);
		Ffmpeg("-i", picture, "-i", PathOf("good.mp4"), "-map", "0:v", "-map", "1:a", "-c", "copy", PathOf("short-picture.mp4"));
		return PathOf("short-picture.mp4");
	}

	static FileEntry Entry(string path) => DatabaseUtils.Database.Single(e => e.Path == path);
	static IEnumerable<string> Incomplete(ScanEngine engine) => engine.Duplicates.Where(d => d.IsIncomplete).Select(d => d.Path).Order();

	/// <summary>The sampled moments, by whether the file has a frame there.</summary>
	static (double[] Read, double[] Gaps) Moments(string path) {
		var frames = Entry(path).grayBytes.OrderBy(f => f.Key).ToLookup(f => f.Value != null, f => Math.Round(f.Key, 1));
		return (frames[true].ToArray(), frames[false].ToArray());
	}

	[SkippableTheory]
	[InlineData(Decoding.Process)]
	[InlineData(Decoding.Native)]
	[InlineData(Decoding.Worker)]
	public async Task DamagedCopies_AreFoundAndMarked(Decoding decoding) {
		Use(decoding);
		string good = MakeGood(), cut = MakeCutOff(0.65), hole = MakeWithHole(), shortPicture = MakeWithShortPicture();

		var engine = await ScanBy(frames: 3);

		Assert.Equal([cut, good, hole, shortPicture], Found(engine));
		Assert.Single(engine.Duplicates.Select(d => d.GroupId).Distinct());
		Assert.Equal([cut, hole, shortPicture], Incomplete(engine));
		Assert.All(engine.Duplicates, d => Assert.InRange(d.Similarity, 98f, 100f));
		Assert.All(Marks(), m => Assert.Equal(None, m));
		Assert.Equal([2.0, 4.0, 6.0], Moments(good).Read);
		Assert.Equal([6.0], Moments(cut).Gaps);
		Assert.Equal([4.0], Moments(hole).Gaps);
		Assert.Equal([6.0], Moments(shortPicture).Gaps);
		var messages = TakeMessages();
		foreach (var (file, moment) in new[] { (cut, "00:00:06"), (hole, "00:00:04"), (shortPicture, "00:00:06") })
			Assert.Single(messages, m => m == $"'{file}' cannot be read at 1 of 3 sampled moments ({moment}), so it may be damaged or incomplete. It is compared by the other moments.");
		Assert.DoesNotContain(messages, m => m.Contains(good));
	}

	/// <summary>What could not be read is remembered, or every scan would try it again.</summary>
	[SkippableTheory]
	[InlineData(Decoding.Process, false)]
	[InlineData(Decoding.Process, true)]
	[InlineData(Decoding.Native, false)]
	[InlineData(Decoding.Worker, false)]
	public async Task LaterScans_DoNotTryAgain_UnlessAskedTo(Decoding decoding, bool includeNonExisting) {
		Use(decoding);
		string good = MakeGood(), cut = MakeCutOff(0.65);
		await ScanBy(frames: 3);
		byte[] frame = Entry(cut).grayBytes.Values.First(f => f != null)!;
		TakeMessages();

		var engine = await ScanBy(frames: 3, s => s.IncludeNonExistingFiles = includeNonExisting);

		Assert.Equal([cut, good], Found(engine));
		Assert.Equal([cut], Incomplete(engine));
		Assert.DoesNotContain(TakeMessages(), m => m.Contains(cut));

		engine = await ScanBy(frames: 3, s => (s.AlwaysRetryFailedSampling, s.IncludeNonExistingFiles) = (true, includeNonExisting));

		Assert.Equal([cut, good], Found(engine));
		Assert.Equal([cut], Incomplete(engine));
		Assert.Single(TakeMessages(), m => m.Contains("cannot be read at 1 of 3 sampled moments") && m.Contains(cut));
		Assert.Contains(frame, Entry(cut).grayBytes.Values); // only the gap was sampled again
	}

	[SkippableTheory]
	[InlineData(Decoding.Process)]
	[InlineData(Decoding.Native)]
	[InlineData(Decoding.Worker)]
	public async Task RepairedFile_LosesItsMark(Decoding decoding) {
		Use(decoding);
		string good = MakeGood(), cut = MakeCutOff(0.65);
		await ScanBy(frames: 3);

		File.Copy(good, cut, overwrite: true);
		var engine = await ScanBy(frames: 3);

		Assert.Equal([cut, good], Found(engine));
		Assert.Empty(Incomplete(engine));
		Assert.Equal([2.0, 4.0, 6.0], Moments(cut).Read);
	}

	/// <summary>Less than half of the frames is too little to compare a file by. It is excluded like any unreadable one.</summary>
	[SkippableTheory]
	[InlineData(Decoding.Process)]
	[InlineData(Decoding.Native)]
	[InlineData(Decoding.Worker)]
	public async Task FileThatIsMostlyUnreadable_IsExcluded(Decoding decoding) {
		Use(decoding);
		MakeGood();
		string cut = MakeCutOff(0.4);

		Assert.Empty((await ScanBy(frames: 3)).Duplicates);

		Assert.Equal(Failed, Entry(cut).Flags & Failed);
		Assert.Equal([2.0], Moments(cut).Read);
		Assert.Empty(Moments(cut).Gaps); // without the mark, the file is sampled anew
		Assert.Single(TakeMessages(), m => m == $"'{cut}' cannot be read at 2 of 3 sampled moments (00:00:04, 00:00:06), so it may be damaged or incomplete. " +
			"It is excluded from this and future scans (unless 'Always retry failed sampling' is enabled).");

		Assert.Empty((await ScanBy(frames: 3)).Duplicates);
		Assert.DoesNotContain(TakeMessages(), m => m.Contains("cannot be read") && m.Contains(cut));
	}

	/// <summary>
	/// Five files in a row that native decoding cannot read at all turn it off for the rest of the scan. Damaged
	/// files are no reason for that: the other moments show that it works.
	/// </summary>
	[SkippableFact]
	public async Task ManyDamagedFiles_DoNotTurnNativeDecodingOff() {
		Use(Decoding.Native);
		MakeGood();
		string[] cut = Enumerable.Range(1, 7).Select(i => MakeCutOff(0.65, $"cut{i}.mp4")).ToArray();
		File.Delete(PathOf("good.mp4"));

		Assert.Equal(cut, Found(await ScanBy(frames: 3)));

		var messages = TakeMessages();
		Assert.Equal(cut.Length, messages.Count(m => m.Contains("cannot be read at 1 of 3 sampled moments")));
		Assert.DoesNotContain(messages, m => m.Contains("using process mode for the rest of this scan"));
	}

	/// <summary>Dark frames look alike in all videos. A file that shows nothing else is left out, whether complete or not.</summary>
	[SkippableTheory]
	[InlineData(Decoding.Process)]
	[InlineData(Decoding.Native)]
	[InlineData(Decoding.Worker)]
	public async Task DarkVideo_StaysOut_AlsoWhenItIsDamaged(Decoding decoding) {
		Use(decoding);
		MakeGood(brightness: "16");
		string cut = MakeCutOff(0.65);

		Assert.Empty((await ScanBy(frames: 3)).Duplicates);

		Assert.All(DatabaseUtils.Database, e => Assert.True(e.Flags.Has(EntryFlags.TooDark)));
		Assert.Equal([6.0], Moments(cut).Gaps);
	}

	/// <summary>The number of frames can be changed back and forth: a gap of one scan is no failure in the next.</summary>
	[SkippableTheory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task AnotherNumberOfFrames_DoesNotExcludeTheFileForGood(bool includeNonExisting) {
		Use(Decoding.Process);
		string good = MakeGood(), hole = MakeWithHole();
		void Include(Settings s) => s.IncludeNonExistingFiles = includeNonExisting;
		await ScanBy(frames: 3, Include);
		TakeMessages();

		// The only moment that is sampled now is the one that cannot be read.
		Assert.Empty((await ScanBy(frames: 1, Include)).Duplicates);

		Assert.Equal(None, Entry(hole).Flags & Failed);
		Assert.Single(TakeMessages(), m => m == $"'{hole}' cannot be read at 1 of 1 sampled moments (00:00:04), so it may be damaged or incomplete. It is left out of this scan.");
		Assert.Equal([good, hole], Found(await ScanBy(frames: 3, Include)));
	}

	/// <summary>Out of time says nothing about the file: it is left out of one scan, and nothing is remembered as unreadable.</summary>
	[SkippableFact]
	public async Task OutOfTime_IsNoGap_UntilItHappensTwice() {
		Use(Decoding.Process);
		string good = MakeGood(), copy = PathOf("copy.mp4");
		File.Copy(good, copy);
		var timeLimits = (FFToolsUtils.FileRunTimeoutMs, FFToolsUtils.FileRetryTimeoutMs);
		async Task<ScanEngine> ScanThatRunsOutOfTime() {
			(FFToolsUtils.FileRunTimeoutMs, FFToolsUtils.FileRetryTimeoutMs) = (700, 2_000);
			var slow = await ScanBy(frames: 3, s => s.CustomFFArguments = Slowed(20));
			(FFToolsUtils.FileRunTimeoutMs, FFToolsUtils.FileRetryTimeoutMs) = timeLimits;
			return slow;
		}
		await ScanBy(frames: 3);
		foreach (FileEntry entry in DatabaseUtils.Database)
			entry.grayBytes.Remove(entry.GetGrayBytesIndex(0.75f, 0));
		DatabaseUtils.SaveDatabase();

		Assert.Empty((await ScanThatRunsOutOfTime()).Duplicates);
		Assert.All(DatabaseUtils.Database, e => Assert.DoesNotContain(null, e.grayBytes.Values));
		Assert.Equal([EntryFlags.SamplingFailed, EntryFlags.SamplingFailed], Marks());

		var engine = await ScanThatRunsOutOfTime();
		Assert.Equal([copy, good], Found(engine));
		Assert.Equal([copy, good], Incomplete(engine));
		Assert.Equal([None, None], Marks());

		engine = await ScanBy(frames: 3, s => s.AlwaysRetryFailedSampling = true);
		Assert.Equal([copy, good], Found(engine));
		Assert.Empty(Incomplete(engine));
	}

	/// <summary>The frames in the results stay side by side: a moment that cannot be read has an empty entry.</summary>
	[SkippableFact]
	public async Task Thumbnails_LeaveAPlaceForWhatCannotBeRead() {
		Use(Decoding.Process);
		string good = MakeGood(), hole = MakeWithHole();
		var engine = await ScanBy(frames: 3);

		await engine.RetrieveThumbnailsForItems(engine.Duplicates);

		var items = engine.Duplicates.ToDictionary(d => d.Path);
		Assert.Equal([true, true, true], items[good].ImageList.Select(i => i.Length > 0));
		Assert.Equal([true, false, true], items[hole].ImageList.Select(i => i.Length > 0));
		Assert.Equal(items[good].ThumbnailTimestamps, items[hole].ThumbnailTimestamps);
		Assert.All(engine.Duplicates, d => Assert.True(d.ThumbnailWidth > 0));
	}

	[SkippableFact]
	public async Task PairTest_ExplainsWhatIsCompared() {
		Use(Decoding.Process);
		string good = MakeGood(), cut = MakeCutOff(0.65), hole = MakeWithHole();
		var engine = await ScanBy(frames: 3);

		string report = await engine.TestFilePairAsync(good, cut);
		Assert.Contains("A: sampled at 2.0s, 4.0s, 6.0s", report);
		Assert.Contains("B: sampled at 2.0s, 4.0s (cannot be read at 6.0s)", report);
		Assert.Contains("Frame 3: not compared, B cannot be read there", report);
		Assert.Contains("DETECTED — these two files would be reported as duplicates", report);
		Assert.DoesNotContain("NOT DETECTED", report);

		report = await engine.TestFilePairAsync(cut, hole);
		Assert.Contains("FAIL — only 1 of 3 sampled frames can be read in both files, at least 2 are needed.", report);
		Assert.Contains("NOT DETECTED", report);
	}

	sealed class RecordingSink : IEmbeddingFrameSink {
		public readonly List<double> Moments = new();
		public bool WantsEmbedding(FileEntry entry, double positionKey) => !Moments.Contains(positionKey);
		public void SubmitFrame(FileEntry entry, double positionKey, byte[] rgb224) => Moments.Add(positionKey);
	}

	/// <summary>The AI comparison gets the frames that can be read.</summary>
	[SkippableTheory]
	[InlineData(Decoding.Process)]
	[InlineData(Decoding.Native)]
	[InlineData(Decoding.Worker)]
	public void AiFrames_AreTakenWhereTheFileCanBeRead(Decoding decoding) {
		Use(decoding);
		MakeGood();
		string hole = MakeWithHole();
		var positions = ScanEngine.BuildSamplePositions(3);
		var settings = new Settings {
			UseNativeFfmpegBinding = decoding != Decoding.Process, IsolateNativeDecoding = decoding == Decoding.Worker,
			HardwareAccelerationMode = FFHardwareAccelerationMode.none,
		};
		FfmpegEngine.ApplyDecodeSettings(settings);
		try {
			var entry = new FileEntry(hole) { mediaInfo = FFProbeEngine.GetMediaInfo(hole, false) };
			var sink = new RecordingSink();

			Assert.True(FfmpegEngine.GetGrayBytesFromVideo(entry, positions, 0, false, embeddingSink: sink));

			Assert.Equal([2.0, 6.0], sink.Moments.Select(m => Math.Round(m, 1)).Order());
			Assert.Equal([true, false, true], positions.Select(p => entry.grayBytes[entry.GetGrayBytesIndex(p, 0)] != null));
		}
		finally {
			FfmpegEngine.DecodeWorkers?.Dispose();
		}
	}
}
