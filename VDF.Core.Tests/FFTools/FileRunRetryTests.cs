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
using System.Text;
using VDF.Core.FFTools;
using VDF.Core.Utils;

namespace VDF.Core.Tests.FFTools;

/// <summary>
/// FFmpeg running out of time says little about the file: on a busy computer a child at Idle
/// priority hardly gets any processor time. So a file gets a second run, at normal priority.
/// </summary>
[Collection("FfmpegEngineStatics")] // changes the time limits every FFmpeg run uses
public sealed class FileRunRetryTests : IDisposable {
	readonly string dir = Directory.CreateTempSubdirectory("vdf-retry").FullName;
	readonly (int Run, int Retry) limits = (FFToolsUtils.FileRunTimeoutMs, FFToolsUtils.FileRetryTimeoutMs);
	readonly string file = $"clip-{Guid.NewGuid():N}.mkv";
	readonly List<string> messages = new();

	public FileRunRetryTests() => Logger.Instance.LogEntryAdded += Listen;

	public void Dispose() {
		Logger.Instance.LogEntryAdded -= Listen;
		(FFToolsUtils.FileRunTimeoutMs, FFToolsUtils.FileRetryTimeoutMs) = limits;
		try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
	}

	void Listen(LogEntry entry) {
		if (entry.Message.Contains(file))
			lock (messages) messages.Add(entry.Message);
	}

	// The pause gives VDF the time to set the child's priority before the child looks at it.
	static readonly string PrintPriority = OperatingSystem.IsWindows() ?
		"ping -n 2 127.0.0.1 > nul & powershell -NoProfile -NonInteractive -Command \"(Get-Process -Id $PID).PriorityClass\"" :
		"sleep 1; ps -o ni= -p $$";
	static readonly string Hang = OperatingSystem.IsWindows() ? "ping -n 20 127.0.0.1 > nul" : "sleep 20";
	const string Fail = "exit 3";

	/// <summary>A child that runs <paramref name="first"/> when it is started, and <paramref name="later"/> from the second time on.</summary>
	ProcessStartInfo Child(string first, string later) {
		bool windows = OperatingSystem.IsWindows();
		string script = Path.Combine(dir, windows ? "child.cmd" : "child.sh"), started = Path.Combine(dir, "started");
		File.WriteAllText(script, windows ?
			$"@echo off\r\nif exist \"{started}\" goto later\r\ntype nul > \"{started}\"\r\n{first}\r\ngoto :eof\r\n:later\r\n{later}\r\n" :
			$"if [ -e '{started}' ]; then\n{later}\nelse\ntouch '{started}'\n{first}\nfi\n");
		var psi = new ProcessStartInfo { FileName = windows ? "cmd.exe" : "/bin/sh", CreateNoWindow = true };
		if (windows)
			psi.Arguments = $"/c \"{script}\"";
		else
			psi.ArgumentList.Add(script);
		return psi;
	}

	static string Text(FFToolsUtils.ToolOutput output) => Encoding.UTF8.GetString(output.Stdout).Trim();

	[Fact]
	public void FirstRun_LeavesTheProcessorToOtherPrograms() {
		FFToolsUtils.FileRunTimeoutMs = 60_000;

		string priority = Text(FFToolsUtils.RunOnFile(Child(PrintPriority, Fail), "FFmpeg", file, default));

		Assert.Equal(OperatingSystem.IsWindows() ? "Idle" : "19", priority);
		Assert.Empty(messages);
	}

	[Fact]
	public void OutOfTime_RunsOnceMoreAtNormalPriority() {
		FFToolsUtils.FileRunTimeoutMs = 2_000;

		string priority = Text(FFToolsUtils.RunOnFile(Child(Hang, PrintPriority), "FFmpeg", file, default));

		Assert.Equal(OperatingSystem.IsWindows() ? "Normal" : "0", priority);
		Assert.Equal($"FFmpeg did not finish in time, trying once more at normal priority: {file}", Assert.Single(messages));
	}

	[Fact]
	public void OutOfTimeTwice_GivesUp() {
		(FFToolsUtils.FileRunTimeoutMs, FFToolsUtils.FileRetryTimeoutMs) = (600, 600);
		var watch = Stopwatch.StartNew();

		var error = Assert.Throws<TimeoutException>(() => FFToolsUtils.RunOnFile(Child(Hang, Hang), "FFmpeg", file, default));

		Assert.Contains(file, error.Message);
		Assert.Single(messages);
		Assert.InRange(watch.Elapsed.TotalSeconds, 1.1, 15);
	}

	[Fact]
	public void FailedRun_IsNotRepeated() {
		Assert.Equal(3, FFToolsUtils.RunOnFile(Child(Fail, Hang), "FFmpeg", file, default).ExitCode);
		Assert.Empty(messages);
	}

	[Fact]
	public void Stop_EndsTheRunAndStartsNoOther() {
		using var stop = new CancellationTokenSource(500);
		// Without a shell around it, whose own children would keep the pipes open a while longer.
		var child = OperatingSystem.IsWindows() ? new ProcessStartInfo("ping", "-n 60 127.0.0.1") : new ProcessStartInfo("sleep", "60");
		child.CreateNoWindow = true;
		var watch = Stopwatch.StartNew();

		Assert.ThrowsAny<OperationCanceledException>(() => FFToolsUtils.RunOnFile(child, "FFmpeg", file, stop.Token));

		Assert.InRange(watch.Elapsed.TotalSeconds, 0.4, 10); // the first run alone could take 15
		Assert.Empty(messages);
	}
}
