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

namespace VDF.IntegrationTests.Fixtures;

/// <summary>
/// Real scans of a temporary folder with a database of its own. Frames are read by the FFmpeg
/// process unless a test chooses otherwise. Whatever a scan leaves in statics is put back.
/// </summary>
public abstract class ScanTestBase : IDisposable {
	/// <summary>Who reads the frames: the FFmpeg process, its libraries in this process, or those in a worker process.</summary>
	public enum Decoding { Process, Native, Worker }

	/// <summary>For the scans of this test (<see cref="Use"/>).</summary>
	protected Decoding UsedDecoding { get; private set; }

	protected FfmpegFixture Fixture { get; }
	protected string Videos { get; }
	protected string DatabaseFolder { get; }
	readonly FfmpegStaticStateGuard _guard = new();
	readonly string _dir = Directory.CreateTempSubdirectory("vdf-scan-test").FullName;
	readonly List<string> _messages = new();

	protected ScanTestBase(FfmpegFixture fixture) {
		Fixture = fixture;
		Videos = Directory.CreateDirectory(Path.Combine(_dir, "videos")).FullName;
		DatabaseFolder = Directory.CreateDirectory(Path.Combine(_dir, "db")).FullName;
		Logger.Instance.LogEntryAdded += Listen;
	}

	public virtual void Dispose() {
		Logger.Instance.LogEntryAdded -= Listen;
		_guard.Dispose();
		// In memory only: the entries outlive the engine and would be part of the next test's scan.
		DatabaseUtils.Database.Clear();
		DatabaseUtils.CustomDatabaseFolder = null;
		DatabaseUtils.InvalidateDatabaseFolder();
		try { Directory.Delete(_dir, true); } catch { /* best effort */ }
	}

	/// <summary>Skips the test where frames cannot be read that way.</summary>
	protected void Use(Decoding decoding) {
		Skip.If(!Fixture.FfmpegCliAvailable, Fixture.FfmpegNotFoundReason);
		Skip.If(decoding != Decoding.Process && !Fixture.NativeBindingAvailable, "FFmpeg native libraries not available");
		if (decoding == Decoding.Worker) {
			string? cli = DecodeWorkerTests.FindCli();
			Skip.If(cli == null, "vdf-cli build not found next to the test project");
			DecodeWorkerPool.ConfigureLauncher(cli);
		}
		UsedDecoding = decoding;
	}

	protected static void Ffmpeg(params string[] arguments) {
		var psi = new ProcessStartInfo(FfmpegEngine.FFmpegPath) { RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
		foreach (string arg in new[] { "-hide_banner", "-loglevel", "error", "-nostdin", "-y" }.Concat(arguments))
			psi.ArgumentList.Add(arg);
		using var process = Process.Start(psi)!;
		string error = process.StandardError.ReadToEnd();
		process.WaitForExit();
		Assert.True(process.ExitCode == 0, error);
	}

	void Listen(LogEntry entry) { lock (_messages) _messages.Add(entry.Message); }

	/// <summary>Returns what was logged since the last call.</summary>
	protected List<string> TakeMessages() {
		lock (_messages) {
			var taken = _messages.ToList();
			_messages.Clear();
			return taken;
		}
	}

	/// <summary>Custom FFmpeg arguments that make every frame of the 25 fps test clips take this long and leave its picture alone.</summary>
	protected static string Slowed(double seconds) =>
		$"-vf tpad=start={(int)(25 * seconds)},realtime,trim=start_frame={(int)(25 * seconds)}";

	/// <summary>Copies of one clip, so that a complete scan reports every one of them.</summary>
	protected string[] MakeCopies(int count, string? clip = null) {
		Skip.If(!Fixture.FfmpegCliAvailable, Fixture.FfmpegNotFoundReason);
		clip ??= Fixture.H264_8bit;
		Skip.If(clip == null, "H264 test video not generated");
		var copies = Enumerable.Range(1, count).Select(i => Path.Combine(Videos, $"copy{i}.mp4")).ToArray();
		foreach (string copy in copies)
			File.Copy(clip!, copy);
		return copies;
	}

	protected void Configure(Settings settings) {
		settings.CustomDatabaseFolder = DatabaseFolder;
		settings.IncludeList.Add(Videos);
		(settings.UseNativeFfmpegBinding, settings.IsolateNativeDecoding) = (UsedDecoding != Decoding.Process, UsedDecoding == Decoding.Worker);
		settings.HardwareAccelerationMode = FFHardwareAccelerationMode.none;
		settings.MaxDegreeOfParallelism = 4;
	}

	protected async Task<ScanEngine> Scan(Action<Settings>? configure = null) {
		var engine = new ScanEngine();
		Configure(engine.Settings);
		configure?.Invoke(engine.Settings);
		var finished = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		engine.ScanDone += (_, _) => finished.TrySetResult(true);
		engine.ScanAborted += (_, _) => finished.TrySetResult(false);
		engine.StartSearch();
		Assert.True(await finished.Task.WaitAsync(TimeSpan.FromSeconds(60)), "The scan aborted.");
		return engine;
	}

	protected static IEnumerable<string> Found(ScanEngine engine) => engine.Duplicates.Select(d => d.Path).Order();

	/// <summary>What the last scan holds against each file.</summary>
	protected static IEnumerable<EntryFlags> Marks() => DatabaseUtils.Database.Select(e =>
		e.Flags & (EntryFlags.SamplingFailed | EntryFlags.ThumbnailError | EntryFlags.MetadataError));
}
