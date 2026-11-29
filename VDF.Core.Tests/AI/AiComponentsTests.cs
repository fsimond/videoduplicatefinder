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

using System.Runtime.InteropServices;
using VDF.Core.AI;

namespace VDF.Core.Tests.AI;

public class AiComponentsTests {

	static string CurrentRid =>
		(RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win" : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "osx" : "linux") + "-" +
		(RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64");

	[Fact]
	public void RuntimeDownloadPlans_PreferThePinnedNuGetPackage() {
		var plans = AiComponents.GetRuntimeDownloadPlans();

		var nuget = plans[0];
		Assert.Equal("NuGet", nuget.Source);
		Assert.Equal($"https://api.nuget.org/v3-flatcontainer/microsoft.ml.onnxruntime/{AiComponents.RuntimeVersion}/microsoft.ml.onnxruntime.{AiComponents.RuntimeVersion}.nupkg",
			nuget.Url.AbsoluteUri);
		Assert.Equal($"runtimes/{CurrentRid}/native", nuget.LibraryDirectory);
		Assert.Equal(AiComponents.RuntimeNuGetSha512, nuget.Sha512Base64);
	}

	[Fact]
	public void RuntimeDownloadPlans_KeepTheGitHubReleaseAsFallback() {
		var release = AiComponents.GetRuntimeDownloadPlans()[1];

		Assert.Equal("GitHub", release.Source);
		Assert.Contains("github.com/microsoft/onnxruntime/releases/download", release.Url.AbsoluteUri);
		Assert.Contains($"v{AiComponents.RuntimeVersion}", release.Url.AbsoluteUri);
		Assert.Contains(AiComponents.RuntimeVersion, release.ArchiveFileName);
		Assert.Equal("lib", release.LibraryDirectory);
		if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) {
			Assert.StartsWith("onnxruntime-win-", release.ArchiveFileName);
			Assert.EndsWith(".zip", release.ArchiveFileName);
		}
		else {
			Assert.EndsWith(".tgz", release.ArchiveFileName);
		}
	}

	[Fact]
	public void RuntimeNuGetSha512_IsPinned() {
		// The download verifies against this constant — a typo would brick the feature.
		Assert.Equal(64, Convert.FromBase64String(AiComponents.RuntimeNuGetSha512).Length);
	}

	[Fact]
	public void ExtractZipFolder_TakesOnlyTheFilesOfThatFolder() {
		string root = Path.Combine(Path.GetTempPath(), "vdf-ai-zip-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
		try {
			string zipPath = Path.Combine(root, "package.nupkg");
			using (var zip = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create)) {
				foreach (string name in new[] {
					"runtimes/win-x64/native/onnxruntime.dll",
					"runtimes/win-x64/native/onnxruntime.lib",
					"runtimes/win-x64/native/sub/other.dll",
					"runtimes/linux-x64/native/libonnxruntime.so",
					"runtimes/win-x64/native/../../../evil.dll",
				}) {
					using var writer = new StreamWriter(zip.CreateEntry(name).Open());
					writer.Write(name);
				}
			}
			string target = Path.Combine(root, "native");

			int count = AiComponents.ExtractZipFolder(zipPath, "runtimes/win-x64/native", target);

			Assert.Equal(2, count);
			Assert.Equal(new[] { "onnxruntime.dll", "onnxruntime.lib" },
				Directory.GetFiles(target).Select(Path.GetFileName).OrderBy(n => n));
			Assert.False(File.Exists(Path.Combine(root, "evil.dll")));
			Assert.Equal(0, AiComponents.ExtractZipFolder(zipPath, "runtimes/osx-arm64/native", Path.Combine(root, "none")));
		}
		finally {
			Directory.Delete(root, recursive: true);
		}
	}

	[Theory]
	[InlineData("onnxruntime.dll", true)]
	[InlineData("onnxruntime_providers_shared.dll", true)]
	[InlineData("libonnxruntime.so", true)]
	[InlineData("libonnxruntime.so.1.23.2", true)]
	[InlineData("libonnxruntime.1.23.2.dylib", true)]
	[InlineData("onnxruntime.lib", false)]
	[InlineData("onnxruntime.pdb", false)]
	[InlineData("README.md", false)]
	public void IsRuntimeLibraryFile_KeepsSharedLibrariesOnly(string name, bool expected) {
		Assert.Equal(expected, AiComponents.IsRuntimeLibraryFile(Path.Combine("x", name)));
	}

	[Fact]
	public void ModelSha256_IsPinned() {
		// The download verifies against this constant — a typo would brick the feature.
		Assert.Equal(64, AiComponents.ModelSha256.Length);
		Assert.All(AiComponents.ModelSha256, c => Assert.True(Uri.IsHexDigit(c)));
	}

	[Theory]
	[InlineData(false, false, false)]
	[InlineData(true, false, true)]
	[InlineData(false, true, true)]
	[InlineData(true, true, true)]
	public void NeedsAiComponents_TracksEveryAiFeature(bool union, bool partial, bool expected) {
		var settings = new Settings { UseAiMatching = union, EnableAiPartialDetection = partial };
		Assert.Equal(expected, settings.NeedsAiComponents);
	}

	[Fact]
	public void NeedsAiComponents_IsNotSerializedIntoSettingsJson() {
		// Computed gate only — persisting it would add a dead key that a hand-edited
		// settings file could set to a value the getter then silently contradicts.
		string json = System.Text.Json.JsonSerializer.Serialize(
			new Settings { UseAiMatching = true }, VDF.Core.Utils.CoreJsonContext.Default.Settings);
		Assert.DoesNotContain("NeedsAiComponents", json);
	}

	[Fact]
	public async Task RunDownloadsAsync_RunsDownloadsConcurrently() {
		// Each download only completes once the other has started — sequential
		// execution would deadlock here and trip the timeout.
		var aStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var bStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var downloads = new List<Func<CancellationToken, Task>> {
			async ct => { aStarted.SetResult(); await bStarted.Task.WaitAsync(ct); },
			async ct => { bStarted.SetResult(); await aStarted.Task.WaitAsync(ct); },
		};

		await AiComponents.RunDownloadsAsync(downloads, new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
	}

	[Fact]
	public async Task RunDownloadsAsync_FailureCancelsSiblingAndSurfacesTheRealError() {
		var siblingCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var downloads = new List<Func<CancellationToken, Task>> {
			// The sibling: runs "forever" until the failure cancels it. It is FIRST in
			// the list, so a naive Task.WhenAll await would rethrow its cancellation
			// instead of the real error below.
			async ct => {
				try { await Task.Delay(Timeout.Infinite, ct); }
				finally { siblingCanceled.TrySetResult(); }
			},
			ct => Task.FromException(new IOException("model corrupt")),
		};

		var ex = await Assert.ThrowsAsync<IOException>(() =>
			AiComponents.RunDownloadsAsync(downloads, CancellationToken.None));
		Assert.Equal("model corrupt", ex.Message);
		await siblingCanceled.Task.WaitAsync(TimeSpan.FromSeconds(10));
	}

	[Fact]
	public async Task RunDownloadsAsync_UserCancellationSurfacesAsCancellation() {
		using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
		var downloads = new List<Func<CancellationToken, Task>> {
			ct => Task.Delay(Timeout.Infinite, ct),
			ct => Task.Delay(Timeout.Infinite, ct),
		};

		await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
			AiComponents.RunDownloadsAsync(downloads, cts.Token));
	}

	/// <summary>A folder holding a runtime library file that will not load.</summary>
	static string BrokenRuntimeFolder() {
		string folder = Directory.CreateTempSubdirectory("vdf-ai-broken").FullName;
		string name = OperatingSystem.IsWindows() ? "onnxruntime.dll"
			: OperatingSystem.IsMacOS() ? $"libonnxruntime.{AiComponents.RuntimeVersion}.dylib"
			: $"libonnxruntime.so.{AiComponents.RuntimeVersion}";
		File.WriteAllBytes(Path.Combine(folder, name), new byte[4096]);
		return folder;
	}

	/// <summary>
	/// The reported crash: the downloaded runtime would not load (its Visual C++ runtime
	/// was missing), the resolver fell through to default probing, and that bound Windows'
	/// own older System32\onnxruntime.dll, which then failed with "Unable to find an entry
	/// point named 'OrtGetApiBase'" (or an access violation on newer Windows builds).
	/// </summary>
	[Fact]
	public void ResolveRuntimeImport_DownloadThatWillNotLoad_FailsInsteadOfFallingBackToAnotherOnnxRuntime() {
		string folder = BrokenRuntimeFolder();
		try {
			string lib = Directory.GetFiles(folder).Single();

			var ex = Assert.Throws<InvalidOperationException>(() => AiComponents.ResolveRuntimeImport("onnxruntime", lib));

			Assert.Contains(lib, ex.Message);
			Assert.Contains(AiComponents.RuntimeVersion, ex.Message);
		}
		finally {
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public void ResolveRuntimeImport_NothingDownloaded_FallsThroughToDefaultProbing() {
		// Test runs (and a runtime placed next to the executable) rely on default probing.
		Assert.Equal(IntPtr.Zero, AiComponents.ResolveRuntimeImport("onnxruntime", null));
		Assert.Equal(IntPtr.Zero, AiComponents.ResolveRuntimeImport("kernel32", @"C:\does\not\matter.dll"));
	}

	[Fact]
	public void EnsureReady_RuntimeThatWillNotLoad_FailsBeforeTheScanStarts() {
		string folder = BrokenRuntimeFolder();
		File.WriteAllText(Path.Combine(folder, "runtime.version"), AiComponents.RuntimeVersion);
		File.WriteAllBytes(Path.Combine(folder, AiComponents.ModelFileName), new byte[16]);
		try {
			AiComponents.TestAiFolder.Value = folder;
			// Every file is in place, so the settings page says Ready...
			Assert.Equal(AiComponentsState.Ready, AiComponents.GetState());

			// ...but the scan start (PrepareSearch / PrepareCompare) must stop with the reason.
			var ex = Assert.Throws<InvalidOperationException>(AiComponents.EnsureReady);
			Assert.Contains("could not be loaded", ex.Message);
		}
		finally {
			AiComponents.TestAiFolder.Value = null;
			Directory.Delete(folder, true);
		}
	}

	[Fact]
	public void DescribeRuntimeLoadFailure_NamesTheMissingVcRuntimeAndWhereToGetIt() {
		string message = AiComponents.DescribeRuntimeLoadFailure(@"C:\vdf\ai\onnxruntime.dll", "The specified module could not be found.",
			new[] { "VCRUNTIME140_1.dll", "MSVCP140_1.dll" });

		Assert.Contains(@"C:\vdf\ai\onnxruntime.dll", message);
		Assert.Contains("The specified module could not be found.", message);
		Assert.Contains("Visual C++ Redistributable", message);
		Assert.Contains("VCRUNTIME140_1.dll, MSVCP140_1.dll", message);
		Assert.Contains("https://aka.ms/vc14/vc_redist.", message);
	}

	[Fact]
	public void DescribeRuntimeLoadFailure_DoesNotBlameTheVcRuntimeWhenItIsInstalled() {
		string message = AiComponents.DescribeRuntimeLoadFailure("/state/ai/libonnxruntime.so.1.23.2", "invalid ELF header", Array.Empty<string>());

		Assert.Contains("invalid ELF header", message);
		Assert.DoesNotContain("Visual C++", message);
	}

	[Fact]
	public void MissingVcRuntimeLibraries_ReportsExactlyWhatTheSystemLacks() {
		List<string> missing = AiComponents.MissingVcRuntimeLibraries();

		if (!OperatingSystem.IsWindows()) {
			Assert.Empty(missing);
			return;
		}
		// No false alarms where the redistributable is installed (a misspelled name would
		// show up here), and every absent one is named.
		string[] expected = new[] { "VCRUNTIME140.dll", "VCRUNTIME140_1.dll", "MSVCP140.dll", "MSVCP140_1.dll" }
			.Where(dll => !File.Exists(Path.Combine(Environment.SystemDirectory, dll)))
			.ToArray();
		Assert.Equal(expected, missing);
	}

	[Fact]
	public void EnsureReady_HonorsTestOverride() {
		string? prev = AiComponents.TestOverrideModelPath;
		try {
			AiComponents.TestOverrideModelPath = @"D:\some\model.onnx";
			AiComponents.EnsureReady(); // must not throw
			Assert.Equal(@"D:\some\model.onnx", AiComponents.ModelPath);
		}
		finally {
			AiComponents.TestOverrideModelPath = prev;
		}
	}
}
