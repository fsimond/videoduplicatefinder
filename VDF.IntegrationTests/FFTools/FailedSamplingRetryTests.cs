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


using System.IO.Pipes;
using VDF.Core;
using VDF.Core.FFTools;
using VDF.Core.FFTools.DecodeWorker;
using VDF.Core.Utils;
using VDF.IntegrationTests.Fixtures;

namespace VDF.IntegrationTests.FFTools;

/// <summary>
/// On a busy computer FFmpeg can run out of time on a perfectly readable file, which used to be
/// marked as failed for good: every later scan skipped it, a successful retry left the mark in
/// place, and "Clean database" deleted the entry.
/// </summary>
[Collection("Ffmpeg")]
public sealed class FailedSamplingRetryTests(FfmpegFixture fixture) : ScanTestBase(fixture) {
	const EntryFlags None = 0;
	const EntryFlags OutOfTime = EntryFlags.SamplingFailed;
	const EntryFlags Failed = EntryFlags.SamplingFailed | EntryFlags.ThumbnailError;
	const EntryFlags OldMark = EntryFlags.ThumbnailError; // all that older versions stored

	readonly (int, int) _defaultTimeLimits = (FFToolsUtils.FileRunTimeoutMs, FFToolsUtils.FileRetryTimeoutMs);

	/// <summary>FFmpeg gets 0.7 + 2 s for a frame that takes it 20: enough only for FFprobe.</summary>
	async Task<ScanEngine> ScanThatRunsOutOfTime() {
		(FFToolsUtils.FileRunTimeoutMs, FFToolsUtils.FileRetryTimeoutMs) = (700, 2_000);
		var engine = await Scan(s => s.CustomFFArguments = Slowed(20));
		(FFToolsUtils.FileRunTimeoutMs, FFToolsUtils.FileRetryTimeoutMs) = _defaultTimeLimits;
		return engine;
	}

	/// <summary>Scans once and leaves every file with this mark in the database, which the next scan reads.</summary>
	async Task ScanAndMark(EntryFlags mark, bool keepFrames) {
		await Scan();
		foreach (FileEntry entry in DatabaseUtils.Database) {
			entry.Flags.Set(mark);
			if (keepFrames) continue;
			entry.grayBytes.Clear();
			entry.PHashes.Clear();
		}
		DatabaseUtils.SaveDatabase();
	}

	[SkippableFact]
	public async Task SlowFile_GetsASecondRunInTheSameScan() {
		string[] copies = MakeCopies(2);
		FFToolsUtils.FileRunTimeoutMs = 1_000;

		var engine = await Scan(s => s.CustomFFArguments = Slowed(2.5));

		Assert.Equal(copies, Found(engine));
		Assert.All(Marks(), m => Assert.Equal(None, m));
		var messages = TakeMessages();
		Assert.All(copies, c => Assert.Contains($"FFmpeg did not finish in time, trying once more at normal priority: {c}", messages));
	}

	[SkippableFact]
	public async Task OutOfTime_LeavesTheFileOutOfOneScanOnly() {
		string[] copies = MakeCopies(2);

		Assert.Empty((await ScanThatRunsOutOfTime()).Duplicates);

		Assert.Equal([OutOfTime, OutOfTime], Marks());
		var messages = TakeMessages();
		Assert.All(copies, c => Assert.Contains($"FFmpeg ran out of time on '{c}'. The file is left out of this scan, the next scan tries it again.", messages));
		DatabaseUtils.CleanupDatabase();
		Assert.Equal(2, DatabaseUtils.Database.Count);

		Assert.Equal(copies, Found(await Scan()));
		Assert.Equal([None, None], Marks());
	}

	[SkippableFact]
	public async Task OutOfTimeInTwoScansInARow_CountsAsFailed() {
		string[] copies = MakeCopies(2);
		await ScanThatRunsOutOfTime();
		await ScanThatRunsOutOfTime();
		Assert.Equal([Failed, Failed], Marks());

		// Or a file that FFmpeg hangs on would hold up every scan.
		Assert.Empty((await Scan()).Duplicates);
		Assert.Equal([Failed, Failed], Marks());

		Assert.Equal(copies, Found(await Scan(s => s.AlwaysRetryFailedSampling = true)));
		Assert.Equal([None, None], Marks());
	}

	[SkippableTheory]
	[InlineData(OldMark, true, false, false)] // where "Always retry" had already read the frames
	[InlineData(OldMark, false, false, false)]
	[InlineData(OldMark, true, false, true)]
	[InlineData(Failed, true, true, false)]
	[InlineData(Failed, false, true, false)]
	[InlineData(Failed, false, true, true)]
	public async Task MarkedFile_IsBackOnceItsFramesAreRead(EntryFlags mark, bool framesCached, bool alwaysRetry, bool includeNonExisting) {
		string[] copies = MakeCopies(2);
		await ScanAndMark(mark, keepFrames: framesCached);

		var engine = await Scan(s => (s.AlwaysRetryFailedSampling, s.IncludeNonExistingFiles) = (alwaysRetry, includeNonExisting));

		Assert.Equal(copies, Found(engine));
		Assert.Equal([None, None], Marks());
		DatabaseUtils.CleanupDatabase();
		Assert.Equal(2, DatabaseUtils.Database.Count);
	}

	/// <summary>With native decoding inside VDF an old mark may stand for a file that crashed it.</summary>
	[SkippableTheory]
	[InlineData(Failed, false)]
	[InlineData(OldMark, true)]
	public async Task MarkedFile_StaysOut(EntryFlags mark, bool nativeInsideVdf) {
		Skip.If(nativeInsideVdf && !Fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		MakeCopies(2);
		await ScanAndMark(mark, keepFrames: false);

		var engine = await Scan(s => (s.UseNativeFfmpegBinding, s.IsolateNativeDecoding) = (nativeInsideVdf, false));

		Assert.Empty(engine.Duplicates);
		Assert.Equal([mark, mark], Marks());
		Assert.All(DatabaseUtils.Database, e => Assert.Empty(e.grayBytes)); // not even read
	}

	[SkippableFact]
	public async Task UnreadableFile_IsReadInOneScanOnly() {
		Skip.If(Fixture.H264_FullyCorrupted == null, "Corrupted test video not generated");
		string broken = Path.Combine(Videos, "broken.mp4");
		File.Copy(Fixture.H264_FullyCorrupted!, broken);

		await Scan();
		Assert.Equal([Failed], Marks());
		Assert.Contains(TakeMessages(), m => m.Contains("Failed to retrieve") && m.Contains(broken));

		await Scan();
		Assert.Equal([Failed], Marks());
		Assert.DoesNotContain(TakeMessages(), m => m.Contains("Failed to retrieve") && m.Contains(broken));
	}

	/// <summary>A decode worker that has to fall back to the FFmpeg process passes on why that gave no frame.</summary>
	[SkippableTheory]
	[InlineData(20, true)]
	[InlineData(0.1, false)]
	public async Task Worker_SaysWhenFfmpegRanOutOfTime(double secondsPerFrame, bool runsOut) {
		string file = MakeCopies(1)[0];
		using var toWorker = new AnonymousPipeServerStream(PipeDirection.Out);
		using var fromWorker = new AnonymousPipeServerStream(PipeDirection.In);
		using var workerInput = new AnonymousPipeClientStream(PipeDirection.In, toWorker.ClientSafePipeHandle);
		using var workerOutput = new AnonymousPipeClientStream(PipeDirection.Out, fromWorker.ClientSafePipeHandle);
		Task<int> loop = Task.Run(() => DecodeWorkerHost.Run(workerInput, workerOutput));
		var reader = new BinaryReader(fromWorker);
		Assert.Equal(DecodeWorkerProtocol.HelloMagic, reader.ReadUInt32());
		Assert.Equal(DecodeWorkerProtocol.ProtocolVersion, reader.ReadInt32());
		reader.ReadBoolean();
		FfmpegEngine.UseNativeBinding = false; // as if the native decoder could not read the file
		if (runsOut)
			(FFToolsUtils.FileRunTimeoutMs, FFToolsUtils.FileRetryTimeoutMs) = (300, 300);

		var writer = new BinaryWriter(toWorker);
		writer.Write((byte)DecodeWorkerProtocol.RequestKind.Thumbnail);
		new DecodeConfig(FFHardwareAccelerationMode.none, Slowed(secondsPerFrame), FastAnalysisDecode: true, ExtendedLogging: false, FilesAtOnce: 1).Write(writer);
		writer.Write(file);
		writer.Write(TimeSpan.FromSeconds(1).Ticks);
		writer.Write((byte)1); // gray
		writer.Write((byte)0); // full size
		writer.Write(0); // maximum width
		writer.Write(0); // JPEG quality
		writer.Write(true); // software decoding only
		writer.Write(false); // RGB
		writer.Flush();

		while ((DecodeWorkerProtocol.FrameKind)reader.ReadByte() == DecodeWorkerProtocol.FrameKind.Log) {
			reader.ReadInt32();
			reader.ReadString();
		}
		Assert.Equal(runsOut, reader.ReadBoolean());
		Assert.Equal(runsOut ? null : 32 * 32, DecodeWorkerProtocol.ReadBytes(reader)?.Length);
		toWorker.Dispose();
		Assert.Equal(0, await loop.WaitAsync(TimeSpan.FromSeconds(10)));
	}
}
