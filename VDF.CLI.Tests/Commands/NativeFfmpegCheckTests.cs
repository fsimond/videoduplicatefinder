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

using System.CommandLine;
using VDF.CLI.Commands;
using VDF.Core;
using VDF.Core.FFTools.FFmpegNative;

namespace VDF.CLI.Tests.Commands;

// Scans use FFmpeg's libraries by default, but they may be missing, or belong to the FFmpeg 8 an older
// VDF used. The CLI then says which version is there, which is needed and how to get on. It only refuses
// to scan when it was told to use them. Swaps the static finder, so the class runs on its own.
[Collection(nameof(NativeFfmpegCheckTests))]
public sealed class NativeFfmpegCheckTests : IDisposable {

	static readonly NativeLibraryMismatch Ffmpeg8 = new(62, 63, Path.Combine(Path.GetTempPath(), "old-vdf", "bin"));
	readonly Func<NativeLibraryMismatch?> findBefore = ScanRunner.FindNativeMismatch;

	public NativeFfmpegCheckTests() {
		FFmpegHelper.TestOverrideLibrariesExist = false;
		ScanRunner.FindNativeMismatch = () => Ffmpeg8;
	}

	public void Dispose() {
		FFmpegHelper.TestOverrideLibrariesExist = null;
		ScanRunner.FindNativeMismatch = findBefore;
	}

	static async Task<(int Exit, string Error)> Run(string commandLine) {
		var errorBefore = Console.Error;
		var error = new StringWriter();
		Console.SetError(error);
		try {
			var root = new RootCommand("vdf-cli") { ScanCommand.Build(), ScanAndCompareCommand.Build() };
			int exit = await root.Parse(commandLine).InvokeAsync();
			return (exit, error.ToString());
		}
		finally {
			Console.SetError(errorBefore);
		}
	}

	static string? Problem(bool nativeBinding, bool askedFor = false) =>
		ScanRunner.NativeFfmpegProblem(new Settings { UseNativeFfmpegBinding = nativeBinding }, askedFor);

	[Theory]
	[InlineData("scan")]
	[InlineData("scan-and-compare")]
	public async Task NativeBindingAskedFor_WithAnotherFfmpeg_StopsBeforeTheScanAndSaysWhy(string command) {
		var (exit, error) = await Run($"{command} --include \"{Path.GetTempPath()}\" --native-ffmpeg");

		Assert.Equal(1, exit);
		// Not from its start: tests that run at the same time may print something as well.
		Assert.Contains($"Error: The FFmpeg libraries in '{Ffmpeg8.Folder}' are FFmpeg 8, but the native binding needs FFmpeg 9.", error);
		Assert.Contains("or run without --native-ffmpeg.", error); // the way out without downloading anything
	}

	[Fact]
	public void NativeBindingByDefault_WithAnotherFfmpeg_SaysThatTheScanTakesLonger() {
		string text = Problem(nativeBinding: true)!;

		Assert.All(text.Split(Environment.NewLine), line => Assert.StartsWith("[scan] ", line));
		Assert.Contains(Ffmpeg8.Folder, text);
		Assert.Contains("The scan starts the FFmpeg program for every frame instead", text);
		Assert.Contains("install the FFmpeg 9 shared libraries", text);
		Assert.Contains("--native-ffmpeg false hides this message", text);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void WithoutAnyLibraries_TheyAreNamed(bool askedFor) {
		ScanRunner.FindNativeMismatch = () => null;

		string text = Problem(nativeBinding: true, askedFor)!;

		Assert.Contains("FFmpeg's libraries were not found (", text);
		Assert.All(FFmpegHelper.GenerateLibraryFileNames(), name => Assert.Contains(name, text));
	}

	[Fact]
	public void WithoutTheNativeBinding_OrWithItsLibraries_AllIsWell() {
		Assert.Null(Problem(nativeBinding: false));

		(FFmpegHelper.TestOverrideLibrariesExist, ScanRunner.FindNativeMismatch) = (true, () => null);
		Assert.Null(Problem(nativeBinding: true));
		Assert.Null(Problem(nativeBinding: true, askedFor: true));
	}
}
