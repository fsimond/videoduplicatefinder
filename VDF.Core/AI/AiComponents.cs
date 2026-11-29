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

using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.ML.OnnxRuntime;
using VDF.Core.Utils;

namespace VDF.Core.AI {
	public enum AiComponentsState { Missing, RuntimeMissing, ModelMissing, Ready }

	public readonly record struct AiDownloadProgress(string Step, long BytesDone, long? BytesTotal);

	/// <summary>
	/// Locates and downloads the two native components AI matching needs: the ONNX Runtime
	/// library (from Microsoft's official Microsoft.ML.OnnxRuntime NuGet package, pinned
	/// version and SHA512) and the DINOv2-small embedding model (SHA256-pinned). Nothing is
	/// bundled with VDF releases — the FFmpeg pattern: opt-in download on first use into
	/// <c>{StateFolder}/ai</c>. Under Native AOT the OnnxRuntime *Managed* wrapper is pure
	/// P/Invoke; a DllImport resolver points its "onnxruntime" import at the downloaded
	/// library, so no native lib has to sit next to the executable.
	/// </summary>
	public static class AiComponents {
		/// <summary>
		/// Pinned ONNX Runtime version. Must match the Microsoft.ML.OnnxRuntime.Managed
		/// PackageReference. 1.23.2 is the newest release that still ships osx-x86_64
		/// binaries (1.24+ dropped Intel macs, which VDF releases still target).
		/// </summary>
		public const string RuntimeVersion = "1.23.2";
		public const string ModelFileName = "dinov2-small-int8.onnx";
		/// <summary>SHA256 of the model file (Xenova/dinov2-small ONNX export, quantized, Apache-2.0).</summary>
		public const string ModelSha256 = "3afdc8bc63b50558d6e5770f5b799bb82455c2311183a2de43803f343a29d917";
		// Primary: mirrored release asset on the VDF repo (stable bytes, hash-pinned).
		// Fallback: the upstream HuggingFace export the mirror was taken from.
		const string ModelPrimaryUrl = "https://github.com/0x90d/videoduplicatefinder/releases/download/ai-models-v1/dinov2-small-int8.onnx";
		const string ModelFallbackUrl = "https://huggingface.co/Xenova/dinov2-small/resolve/main/onnx/model_quantized.onnx";
		const string VersionMarkerFileName = "runtime.version";
		/// <summary>
		/// SHA512 (base64, as NuGet publishes it) of microsoft.ml.onnxruntime.<see cref="RuntimeVersion"/>.nupkg.
		/// Update together with <see cref="RuntimeVersion"/>.
		/// </summary>
		public const string RuntimeNuGetSha512 = "sVAnmG5xfi4JW7YU70jY6z4kSWaCt39tnyRHnqy7QlLIHA4RZ+mBBnzKUKAjhJYyTyPDPy92Wui7MY/kFgs2mA==";

		public static string AiFolder => TestAiFolder.Value ?? Path.Combine(CoreUtils.StateFolder, "ai");
		public static string ModelPath => TestOverrideModelPath ?? Path.Combine(AiFolder, ModelFileName);

		/// <summary>
		/// Test hook: points ModelPath at the checked-in tiny embedder and makes
		/// EnsureReady succeed, so suites exercise the AI pipeline without downloads
		/// (the native runtime comes from the test projects' full OnnxRuntime package).
		/// </summary>
		internal static string? TestOverrideModelPath;

		/// <summary>
		/// Test hook: redirects AiFolder for the calling test's async flow only. AsyncLocal
		/// rather than a static field because OnnxEmbedderTests load the real runtime in
		/// parallel and must not resolve it from another test's folder.
		/// </summary>
		internal static readonly AsyncLocal<string?> TestAiFolder = new();

		static bool resolverInstalled;
		static readonly object resolverLock = new();

		/// <summary>
		/// The Visual C++ runtime the pinned Windows build links dynamically (dumpbin
		/// /dependents of onnxruntime.dll 1.23.2). VDF itself is Native AOT and its FFmpeg
		/// is static, so machines without the redistributable run VDF fine until AI matching
		/// tries to load the runtime. Recheck when bumping RuntimeVersion.
		/// </summary>
		static readonly string[] VcRuntimeLibraries = { "VCRUNTIME140.dll", "VCRUNTIME140_1.dll", "MSVCP140.dll", "MSVCP140_1.dll" };

		public static AiComponentsState GetState() {
			bool runtime = FindRuntimeLibrary() != null && HasCurrentRuntimeVersion();
			bool model = File.Exists(ModelPath);
			if (runtime && model) return AiComponentsState.Ready;
			if (runtime) return AiComponentsState.ModelMissing;
			if (model) return AiComponentsState.RuntimeMissing;
			return AiComponentsState.Missing;
		}

		public static bool IsReady => GetState() == AiComponentsState.Ready;

		/// <summary>
		/// Throws with an actionable message when the components are not present, or when
		/// the runtime is present but cannot be loaded (the scan should fail at its start,
		/// not after the file list has been built).
		/// </summary>
		public static void EnsureReady() {
			if (TestOverrideModelPath != null)
				return;
			AiComponentsState state = GetState();
			if (state != AiComponentsState.Ready)
				throw new InvalidOperationException(
					$"AI matching components are not available ({state}). " +
					$"Download them in Settings → Matching, or place onnxruntime {RuntimeVersion} and {ModelFileName} into '{AiFolder}'.");
			LoadRuntime();
		}

		static bool HasCurrentRuntimeVersion() {
			try {
				string marker = Path.Combine(AiFolder, VersionMarkerFileName);
				return File.Exists(marker) && File.ReadAllText(marker).Trim() == RuntimeVersion;
			}
			catch { return false; }
		}

		/// <summary>The downloaded ONNX Runtime library file, or null when absent.</summary>
		internal static string? FindRuntimeLibrary() {
			try {
				if (!Directory.Exists(AiFolder)) return null;
				// Windows: onnxruntime.dll — Linux: libonnxruntime.so.<ver> — macOS: libonnxruntime.<ver>.dylib
				return Directory.EnumerateFiles(AiFolder)
					.Where(f => {
						string name = Path.GetFileName(f);
						return name.Contains("onnxruntime", StringComparison.OrdinalIgnoreCase) &&
							!name.Contains("providers", StringComparison.OrdinalIgnoreCase) &&
							(name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
							 name.Contains(".so", StringComparison.OrdinalIgnoreCase) ||
							 name.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase));
					})
					.OrderByDescending(f => Path.GetFileName(f).Length) // prefer the fully-versioned real file over a bare symlink copy
					.FirstOrDefault();
			}
			catch { return null; }
		}

		/// <summary>
		/// Routes the Managed wrapper's "onnxruntime" DllImport to the downloaded library.
		/// Must run before the first OnnxRuntime native call (OnnxEmbedder does so).
		/// SetDllImportResolver may only be called once per assembly, hence the guard.
		/// </summary>
		internal static void EnsureResolverInstalled() {
			if (resolverInstalled) return;
			lock (resolverLock) {
				if (resolverInstalled) return;
				NativeLibrary.SetDllImportResolver(typeof(InferenceSession).Assembly,
					(name, _, _) => ResolveRuntimeImport(name, FindRuntimeLibrary()));
				resolverInstalled = true;
			}
		}

		/// <summary>
		/// Loads the downloaded runtime before anything touches an OnnxRuntime type. A load
		/// failure inside the wrapper's static constructor would surface as a
		/// TypeInitializationException that stays cached for the rest of the process, so
		/// installing the missing piece would not help until VDF is restarted.
		/// </summary>
		internal static void LoadRuntime() {
			EnsureResolverInstalled();
			string? lib = FindRuntimeLibrary();
			if (lib != null)
				LoadRuntimeLibrary(lib);
		}

		/// <summary>
		/// The DllImport resolver. Nothing downloaded falls through to default probing (test
		/// runs ship the runtime next to their binaries). A download that will not load must
		/// NOT fall through: Windows has its own onnxruntime.dll in System32 (Windows ML), and
		/// default probing binds to that one. It is an older version, so the wrapper died with
		/// "Unable to find an entry point named 'OrtGetApiBase'" on older Windows builds and
		/// with an access violation on newer ones.
		/// </summary>
		internal static IntPtr ResolveRuntimeImport(string libraryName, string? downloadedLibrary) {
			if (!libraryName.Contains("onnxruntime", StringComparison.OrdinalIgnoreCase) || downloadedLibrary == null)
				return IntPtr.Zero;
			return LoadRuntimeLibrary(downloadedLibrary);
		}

		// Loading an already loaded path just returns the same module, so no caching needed.
		static IntPtr LoadRuntimeLibrary(string lib) {
			try {
				return NativeLibrary.Load(lib);
			}
			catch (Exception e) when (e is DllNotFoundException or BadImageFormatException) {
				throw new InvalidOperationException(DescribeRuntimeLoadFailure(lib, e.Message, MissingVcRuntimeLibraries()), e);
			}
		}

		internal static string DescribeRuntimeLoadFailure(string lib, string reason, IReadOnlyList<string> missingVcRuntime) {
			string message = $"ONNX Runtime {RuntimeVersion} could not be loaded from '{lib}': {reason}";
			if (missingVcRuntime.Count == 0)
				return message;
			string arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
			return message + Environment.NewLine +
				$"The Microsoft Visual C++ Redistributable is missing or outdated (not found: {string.Join(", ", missingVcRuntime)}). " +
				$"Install the current one from https://aka.ms/vc14/vc_redist.{arch}.exe and restart VDF.";
		}

		/// <summary>The VC++ runtime libraries the Windows runtime needs that the OS cannot find.</summary>
		internal static List<string> MissingVcRuntimeLibraries() {
			var missing = new List<string>();
			if (!OperatingSystem.IsWindows())
				return missing;
			foreach (string dll in VcRuntimeLibraries) {
				if (NativeLibrary.TryLoad(dll, out IntPtr handle))
					NativeLibrary.Free(handle);
				else
					missing.Add(dll);
			}
			return missing;
		}

		/// <summary>
		/// Where an ONNX Runtime download comes from and where its native libraries sit inside.
		/// <paramref name="Sha512Base64"/> is checked against the downloaded archive when set.
		/// </summary>
		internal sealed record RuntimeDownloadPlan(string Source, Uri Url, string ArchiveFileName, ArchiveKind Kind,
			string LibraryDirectory, string? Sha512Base64);

		/// <summary>
		/// Download sources for the runtime, tried in order. The NuGet package is the primary:
		/// NuGet.org keeps published packages immutable and available, and the hash is pinned.
		/// It holds every platform (~120 MB). The per-platform archives of the GitHub release
		/// are smaller but no longer reliable: github.com/microsoft/onnxruntime returned 404 in
		/// November 2026, which broke the first-use download on every new install. They stay
		/// as a fallback.
		/// </summary>
		internal static IReadOnlyList<RuntimeDownloadPlan> GetRuntimeDownloadPlans() {
			string os =
				RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "win" :
				RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "osx" :
				RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "linux" :
				throw new PlatformNotSupportedException("AI matching is not supported on this operating system.");
			string arch = RuntimeInformation.ProcessArchitecture switch {
				Architecture.X64 => "x64",
				Architecture.Arm64 => "arm64",
				_ => throw new PlatformNotSupportedException($"AI matching is not supported on {RuntimeInformation.ProcessArchitecture}.")
			};
			string nupkg = $"microsoft.ml.onnxruntime.{RuntimeVersion}.nupkg";
			var nuget = new RuntimeDownloadPlan("NuGet",
				new Uri($"https://api.nuget.org/v3-flatcontainer/microsoft.ml.onnxruntime/{RuntimeVersion}/{nupkg}"),
				nupkg, ArchiveKind.Zip, $"runtimes/{os}-{arch}/native", RuntimeNuGetSha512);

			// The release archives name the architectures differently (osx-x86_64, linux-aarch64).
			string releaseArch = arch == "x64" ? (os == "osx" ? "x86_64" : "x64") : (os == "linux" ? "aarch64" : "arm64");
			string ext = os == "win" ? "zip" : "tgz";
			string file = $"onnxruntime-{os}-{releaseArch}-{RuntimeVersion}.{ext}";
			var release = new RuntimeDownloadPlan("GitHub",
				new Uri($"https://github.com/microsoft/onnxruntime/releases/download/v{RuntimeVersion}/{file}"),
				file, os == "win" ? ArchiveKind.Zip : ArchiveKind.TarGz, "lib", Sha512Base64: null);

			return new[] { nuget, release };
		}

		/// <summary>Downloads whatever is missing (runtime and/or model). Safe to call when Ready.</summary>
		public static async Task DownloadAsync(IProgress<AiDownloadProgress>? progress, CancellationToken token) {
			Directory.CreateDirectory(AiFolder);
			using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };

			var downloads = new List<Func<CancellationToken, Task>>(2);
			if (FindRuntimeLibrary() == null || !HasCurrentRuntimeVersion())
				downloads.Add(ct => DownloadRuntimeAsync(http, progress, ct));
			if (!File.Exists(ModelPath))
				downloads.Add(ct => DownloadModelAsync(http, progress, ct));
			// The two downloads come from different hosts (NuGet.org vs the model
			// mirror), so fetching them concurrently roughly halves the
			// first-use wait. Consumers already key progress off AiDownloadProgress.Step.
			await RunDownloadsAsync(downloads, token);
		}

		/// <summary>
		/// Runs the given downloads concurrently. The first failure cancels the
		/// remaining downloads (no point finishing a 100 MB sibling once the feature
		/// cannot become ready) and its exception surfaces — specifically NOT the
		/// sibling's induced OperationCanceledException, which Task.WhenAll would
		/// otherwise rethrow when the canceled task comes first in the list.
		/// </summary>
		internal static async Task RunDownloadsAsync(IReadOnlyList<Func<CancellationToken, Task>> downloads, CancellationToken token) {
			if (downloads.Count == 0)
				return;
			if (downloads.Count == 1) {
				await downloads[0](token);
				return;
			}
			using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(token);
			List<Task> tasks = downloads.Select(RunOne).ToList();
			async Task RunOne(Func<CancellationToken, Task> download) {
				try {
					await download(linkedCts.Token);
				}
				catch {
					linkedCts.Cancel();
					throw;
				}
			}
			try {
				await Task.WhenAll(tasks);
			}
			catch when (!token.IsCancellationRequested) {
				foreach (Task t in tasks) {
					Exception? real = t.Exception?.InnerExceptions.FirstOrDefault(e => e is not OperationCanceledException);
					if (real != null)
						System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(real).Throw();
				}
				throw;
			}
		}

		static async Task DownloadRuntimeAsync(HttpClient http, IProgress<AiDownloadProgress>? progress, CancellationToken token) {
			var failures = new List<string>();
			Exception? first = null;
			foreach (RuntimeDownloadPlan plan in GetRuntimeDownloadPlans()) {
				try {
					await DownloadRuntimeFromAsync(http, plan, progress, token);
					return;
				}
				catch (Exception e) when (e is not OperationCanceledException) {
					first ??= e;
					failures.Add($"{plan.Source}: {e.Message}");
					Logger.Instance.Warn($"ONNX Runtime download from {plan.Source} ({plan.Url}) failed: {e.Message}");
				}
			}
			throw new IOException($"ONNX Runtime {RuntimeVersion} could not be downloaded ({string.Join("; ", failures)}). " +
				$"You can place it into '{AiFolder}' by hand: the onnxruntime library files and a '{VersionMarkerFileName}' file containing {RuntimeVersion}.", first);
		}

		static async Task DownloadRuntimeFromAsync(HttpClient http, RuntimeDownloadPlan plan, IProgress<AiDownloadProgress>? progress, CancellationToken token) {
			// Per-attempt temp dir: a fixed shared path let two VDF processes (GUI + CLI,
			// or Web + CLI in one container) clobber each other's in-progress download —
			// FileShare.None collisions, or one process's cleanup deleting the other's files.
			string tempRoot = Path.Combine(Path.GetTempPath(), $"VDF.AiDownload.{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempRoot);
			string archivePath = Path.Combine(tempRoot, plan.ArchiveFileName);
			try {
				string runtimeStep = $"ONNX Runtime {RuntimeVersion}";
				await DownloadUtils.DownloadFileAsync(http, plan.Url, archivePath, runtimeStep,
					(done, total) => progress?.Report(new AiDownloadProgress(runtimeStep, done, total)), token);

				if (plan.Sha512Base64 != null) {
					string hash;
					await using (var archive = File.OpenRead(archivePath))
						hash = Convert.ToBase64String(await SHA512.HashDataAsync(archive, token));
					if (!string.Equals(hash, plan.Sha512Base64, StringComparison.Ordinal))
						throw new IOException($"the download failed the integrity check (SHA512 {hash}, expected {plan.Sha512Base64})");
				}

				string extractDir = Path.Combine(tempRoot, "extracted");
				Directory.CreateDirectory(extractDir);
				string? libDir;
				if (plan.Kind == ArchiveKind.Zip && plan.LibraryDirectory.Contains('/')) {
					// The NuGet package holds every platform (~220 MB unpacked); take this one's folder only.
					libDir = Path.Combine(extractDir, "native");
					if (ExtractZipFolder(archivePath, plan.LibraryDirectory, libDir) == 0)
						libDir = null;
				}
				else {
					ArchiveUtils.Extract(archivePath, extractDir, plan.Kind);
					libDir = FindRuntimeLibraryDirectory(extractDir, plan.LibraryDirectory);
				}
				if (libDir == null)
					throw new IOException($"the archive has no '{plan.LibraryDirectory}' directory ({plan.ArchiveFileName})");
				string[] libraries = Directory.EnumerateFiles(libDir).Where(IsRuntimeLibraryFile).ToArray();
				if (libraries.Length == 0)
					throw new IOException($"the archive's '{plan.LibraryDirectory}' directory holds no ONNX Runtime library ({plan.ArchiveFileName})");

				// Purge any previously installed runtime BEFORE copying: the Linux/macOS
				// library names carry the version (libonnxruntime.so.1.23.2), so upgraded
				// installs would otherwise accumulate versions and FindRuntimeLibrary's
				// tie-break could keep loading the stale one while the marker claims the
				// new version — with GetState() reporting Ready, only deleting the ai
				// folder by hand would have recovered.
				foreach (string old in Directory.EnumerateFiles(AiFolder)) {
					string oldName = Path.GetFileName(old);
					if (oldName.Contains("onnxruntime", StringComparison.OrdinalIgnoreCase))
						try { File.Delete(old); } catch { /* loaded/locked — overwritten below */ }
				}
				foreach (string file in libraries)
					File.Copy(file, Path.Combine(AiFolder, Path.GetFileName(file)), overwrite: true);
				await File.WriteAllTextAsync(Path.Combine(AiFolder, VersionMarkerFileName), RuntimeVersion, token);
				if (FindRuntimeLibrary() == null)
					throw new IOException("the archive was extracted but no runtime library was found in it");
			}
			finally {
				try { Directory.Delete(tempRoot, true); } catch { }
			}
		}

		/// <summary>
		/// The extracted directory holding the native libraries: <paramref name="relative"/> under
		/// <paramref name="root"/> (NuGet: runtimes/&lt;rid&gt;/native), or for a single-segment name
		/// the first directory of that name at any depth (release archives:
		/// onnxruntime-&lt;rid&gt;-&lt;version&gt;/lib).
		/// </summary>
		internal static string? FindRuntimeLibraryDirectory(string root, string relative) {
			if (relative.Contains('/')) {
				string direct = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
				return Directory.Exists(direct) ? direct : null;
			}
			return Directory.EnumerateDirectories(root, relative, SearchOption.AllDirectories).FirstOrDefault();
		}

		/// <summary>
		/// Extracts the files directly inside <paramref name="folder"/> (a '/'-separated path in the
		/// zip) into <paramref name="destination"/>, by file name only, so no entry can land outside
		/// it. Returns how many files were extracted.
		/// </summary>
		internal static int ExtractZipFolder(string zipPath, string folder, string destination) {
			string prefix = folder.TrimEnd('/') + "/";
			int count = 0;
			using ZipArchive zip = ZipFile.OpenRead(zipPath);
			foreach (ZipArchiveEntry entry in zip.Entries) {
				string fullName = entry.FullName.Replace('\\', '/');
				if (!fullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
					continue;
				string rest = fullName[prefix.Length..];
				if (rest.Length == 0 || rest.Contains('/'))
					continue; // the folder itself, or a subfolder
				Directory.CreateDirectory(destination);
				entry.ExtractToFile(Path.Combine(destination, rest), overwrite: true);
				count++;
			}
			return count;
		}

		/// <summary>The files worth installing: shared libraries, not import libraries (.lib) or debug symbols.</summary>
		internal static bool IsRuntimeLibraryFile(string path) {
			string name = Path.GetFileName(path);
			return name.Contains("onnxruntime", StringComparison.OrdinalIgnoreCase) &&
				(name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
				 name.EndsWith(".dylib", StringComparison.OrdinalIgnoreCase) ||
				 name.Contains(".so", StringComparison.OrdinalIgnoreCase));
		}

		static async Task DownloadModelAsync(HttpClient http, IProgress<AiDownloadProgress>? progress, CancellationToken token) {
			// Unique temp name for the same two-process reason as the runtime download;
			// the final File.Move is atomic either way.
			string tempPath = ModelPath + $".{Guid.NewGuid():N}.download";
			Action<long, long?> onProgress = (done, total) => progress?.Report(new AiDownloadProgress("AI model", done, total));
			try {
				try {
					await DownloadUtils.DownloadFileAsync(http, new Uri(ModelPrimaryUrl), tempPath, "AI model", onProgress, token);
				}
				catch (Exception e) when (e is not OperationCanceledException) {
					Logger.Instance.Info($"AI model mirror unavailable ({e.Message}), falling back to upstream source.");
					await DownloadUtils.DownloadFileAsync(http, new Uri(ModelFallbackUrl), tempPath, "AI model", onProgress, token);
				}

				string hash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(tempPath, token)));
				if (!hash.Equals(ModelSha256, StringComparison.OrdinalIgnoreCase))
					throw new IOException($"AI model download failed the integrity check (SHA256 {hash}, expected {ModelSha256}).");
				File.Move(tempPath, ModelPath, overwrite: true);
			}
			finally {
				try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
			}
		}

	}
}
