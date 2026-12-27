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
using VDF.IntegrationTests.FFTools;
using VDF.IntegrationTests.Fixtures;

namespace VDF.IntegrationTests;

/// <summary>
/// Stop reported the end of a scan at once and again when it had really ended. A scan started in
/// between took the files the old one was still reading for the cause of a crash, marked them as
/// failed and missed their duplicates.
/// </summary>
[Collection("Ffmpeg")]
public sealed class ScanStopTests(FfmpegFixture fixture) : ScanTestBase(fixture) {
	int _hashed, _done, _aborted;

	ScanEngine NewEngine() {
		var engine = new ScanEngine();
		Configure(engine.Settings);
		engine.BuildingHashesDone += (_, _) => Interlocked.Increment(ref _hashed);
		engine.ScanDone += (_, _) => Interlocked.Increment(ref _done);
		engine.ScanAborted += (_, _) => Interlocked.Increment(ref _aborted);
		return engine;
	}

	static Task Next(Action<EventHandler> subscribe) {
		var raised = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		subscribe((_, _) => raised.TrySetResult());
		return raised.Task.WaitAsync(TimeSpan.FromSeconds(60));
	}

	[SkippableTheory]
	[InlineData(false, 1)]
	[InlineData(true, 1)]
	[InlineData(false, 3)]
	public async Task StopDuringSampling_AbortsOnce_AndTheNextScanIsComplete(bool paused, int stops) {
		string[] copies = MakeCopies(8);
		var engine = NewEngine();
		engine.Settings.CustomFFArguments = Slowed(20); // longer than the first run of a file may take
		var watch = new Stopwatch();
		// The earliest moment a frontend can let the user start again.
		engine.ScanAborted += (_, _) => {
			watch.Stop();
			engine.Settings.CustomFFArguments = string.Empty;
			if (_aborted == 1)
				engine.StartSearch();
		};
		Task listed = Next(h => engine.FilesEnumerated += h), done = Next(h => engine.ScanDone += h);

		engine.StartSearch();
		await listed;
		await Task.Delay(1_000); // four files are being read now
		if (paused)
			engine.Pause();
		watch.Start();
		for (int i = 0; i < stops; i++)
			engine.Stop();
		await done;

		Assert.Equal((1, 1, 1), (_aborted, _hashed, _done));
		Assert.InRange(watch.Elapsed.TotalSeconds, 0, 10); // running FFmpeg processes are not waited for
		Assert.Equal(copies, Found(engine));
		Assert.All(Marks(), m => Assert.Equal((EntryFlags)0, m));
	}

	/// <summary>A decode worker that Stop ends in the middle of a file has not crashed on it.</summary>
	[SkippableFact]
	public async Task StopWhileWorkersDecode_BlamesNoFile() {
		Skip.If(!Fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		string? cli = DecodeWorkerTests.FindCli();
		Skip.If(cli == null, "vdf-cli build not found next to the test project");
		string[] copies = MakeCopies(16, Fixture.H264_SingleKeyframe); // slow to decode
		DecodeWorkerPool.ConfigureLauncher(cli);
		var engine = NewEngine();
		(engine.Settings.UseNativeFfmpegBinding, engine.Settings.IsolateNativeDecoding) = (true, true);
		engine.ScanAborted += (_, _) => {
			if (_aborted == 1)
				engine.StartSearch();
		};
		Task listed = Next(h => engine.FilesEnumerated += h), done = Next(h => engine.ScanDone += h);
		try {
			engine.StartSearch();
			await listed;
			Assert.True(SpinWait.SpinUntil(() => FfmpegEngine.DecodeWorkers!.StartedCount > 0, TimeSpan.FromSeconds(30)));
			await Task.Delay(150); // it is decoding now
			engine.Stop();
			await done;

			Assert.Equal((1, 1, 1), (_aborted, _hashed, _done));
			Assert.Equal(copies.Order(), Found(engine));
			Assert.All(Marks(), m => Assert.Equal((EntryFlags)0, m));
			Assert.DoesNotContain(TakeMessages(), m => m.Contains("crashed"));
		}
		finally {
			FfmpegEngine.DecodeWorkers?.Dispose();
		}
	}

	[SkippableFact]
	public async Task StopBeforeTheCompare_AbortsOnce() {
		MakeCopies(2);
		var engine = NewEngine();
		engine.BuildingHashesDone += (_, _) => engine.Stop();
		Task aborted = Next(h => engine.ScanAborted += h);

		engine.StartSearch();
		await aborted;
		await Task.Delay(500);

		Assert.Equal((1, 1, 0), (_aborted, _hashed, _done));
	}

	/// <summary>When the end is reported, everything the scan has done is on disk.</summary>
	[SkippableFact]
	public async Task Stop_KeepsTheFilesDoneSoFar() {
		MakeCopies(6);
		var engine = NewEngine();
		engine.Settings.MaxDegreeOfParallelism = 1;
		engine.Settings.CustomFFArguments = Slowed(1);
		int saved = -1;
		engine.ScanAborted += (_, _) => {
			DatabaseUtils.Database.Clear();
			DatabaseUtils.LoadDatabase();
			saved = DatabaseUtils.Database.Count(e => e.grayBytes.Count > 0);
		};
		var twoFiles = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		engine.Progress += (_, e) => {
			if (e.CurrentPosition >= 2) twoFiles.TrySetResult();
		};
		Task aborted = Next(h => engine.ScanAborted += h);

		engine.StartSearch();
		await twoFiles.Task.WaitAsync(TimeSpan.FromSeconds(60));
		engine.Stop();
		await aborted;

		Assert.InRange(saved, 2, 5);
		Assert.All(Marks(), m => Assert.Equal((EntryFlags)0, m));
	}

	[SkippableFact]
	public async Task StartWhileAScanRuns_IsRefused() {
		string[] copies = MakeCopies(4);
		var engine = NewEngine();
		engine.FilesEnumerated += (_, _) => {
			engine.StartSearch();
			engine.StartCompare();
		};
		Task done = Next(h => engine.ScanDone += h);

		engine.StartSearch();
		await done;
		await Task.Delay(500);

		Assert.Equal((0, 1, 1), (_aborted, _hashed, _done));
		Assert.Equal(copies, Found(engine));
		Assert.Equal(2, TakeMessages().Count(m => m == "Another scan is still running or stopping, so the new one was not started."));
	}
}
