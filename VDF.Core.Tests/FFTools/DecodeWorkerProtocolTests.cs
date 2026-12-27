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
using VDF.Core.FFTools;
using VDF.Core.FFTools.DecodeWorker;
using VDF.Core.FFTools.FFmpegNative;
using VDF.Core.Utils;

namespace VDF.Core.Tests.FFTools;

// The decode worker loop and the isolation switch, without FFmpeg: the integration tests
// drive real worker processes. Touches FfmpegEngine/Logger statics, so not in parallel
// with other classes that do.
[Collection("FfmpegEngineStatics")]
public sealed class DecodeWorkerProtocolTests : IDisposable {
	readonly bool useNativeBinding = FfmpegEngine.UseNativeBinding;
	readonly DecodeWorkerPool? decodeWorkers = FfmpegEngine.DecodeWorkers;
	readonly FFHardwareAccelerationMode hardwareAcceleration = FfmpegEngine.HardwareAccelerationMode;
	readonly string customArguments = FfmpegEngine.CustomFFArguments;
	readonly bool fastAnalysisDecode = FfmpegEngine.FastAnalysisDecode;

	public void Dispose() {
		FfmpegEngine.UseNativeBinding = useNativeBinding;
		FfmpegEngine.DecodeWorkers = decodeWorkers;
		FfmpegEngine.HardwareAccelerationMode = hardwareAcceleration;
		FfmpegEngine.CustomFFArguments = customArguments;
		FfmpegEngine.FastAnalysisDecode = fastAnalysisDecode;
		DecodeWorkerPool.ConfigureLauncher(null);
		FFmpegHelper.TestOverrideLibrariesExist = null;
		VideoStreamDecoder.FilesInAllWorkers = 0;
	}

	/// <summary>Runs the worker loop on in-process pipes; returns the client ends and the loop's task.</summary>
	static (Stream ToWorker, Stream FromWorker, Task<int> Loop) StartLoop() {
		var toWorker = new AnonymousPipeServerStream(PipeDirection.Out);
		var workerInput = new AnonymousPipeClientStream(PipeDirection.In, toWorker.ClientSafePipeHandle);
		var fromWorker = new AnonymousPipeServerStream(PipeDirection.In);
		var workerOutput = new AnonymousPipeClientStream(PipeDirection.Out, fromWorker.ClientSafePipeHandle);
		Task<int> loop = Task.Run(() => {
			try {
				return DecodeWorkerHost.Run(workerInput, workerOutput);
			}
			finally {
				workerInput.Dispose();
				workerOutput.Dispose();
			}
		});
		return (toWorker, fromWorker, loop);
	}

	static void ReadHandshake(Stream fromWorker) {
		var reader = new BinaryReader(fromWorker);
		Assert.Equal(DecodeWorkerProtocol.HelloMagic, reader.ReadUInt32());
		Assert.Equal(DecodeWorkerProtocol.ProtocolVersion, reader.ReadInt32());
		reader.ReadBoolean(); // native libraries available: depends on the machine
	}

	[Fact]
	public async Task Worker_Handshakes_AndExitsWhenStdinCloses() {
		var (toWorker, fromWorker, loop) = StartLoop();
		try {
			ReadHandshake(fromWorker);
			toWorker.Dispose();
			Assert.Equal(0, await loop.WaitAsync(TimeSpan.FromSeconds(10)));
		}
		finally {
			// Always end the loop: it holds the process-wide logger while it runs.
			toWorker.Dispose();
			fromWorker.Dispose();
			await loop.WaitAsync(TimeSpan.FromSeconds(10));
		}
		// The loop restores the logger it borrowed for forwarding.
		Assert.True(Logger.FileOutputEnabled);
	}

	[Fact]
	public async Task Worker_UnknownRequest_EndsTheLoopSoTheClientSeesADeadWorker() {
		var (toWorker, fromWorker, loop) = StartLoop();
		try {
			ReadHandshake(fromWorker);
			toWorker.WriteByte(0x7F);
			toWorker.Flush();
			Assert.Equal(2, await loop.WaitAsync(TimeSpan.FromSeconds(10)));
		}
		finally {
			toWorker.Dispose();
			fromWorker.Dispose();
			await loop.WaitAsync(TimeSpan.FromSeconds(10));
		}
	}

	[Fact]
	public void DecodeConfig_ReachesTheWorker() {
		var sent = new DecodeConfig(FFHardwareAccelerationMode.d3d11va, "-vf hflip", FastAnalysisDecode: true, ExtendedLogging: true, FilesAtOnce: 7);
		var stream = new MemoryStream();
		sent.Write(new BinaryWriter(stream));
		stream.Position = 0;

		DecodeConfig received = DecodeConfig.Read(new BinaryReader(stream));
		received.Apply();

		Assert.Equal(sent, received);
		Assert.Equal(stream.Length, stream.Position);
		Assert.Equal((FFHardwareAccelerationMode.d3d11va, "-vf hflip", true, 7),
			(FfmpegEngine.HardwareAccelerationMode, FfmpegEngine.CustomFFArguments, FfmpegEngine.FastAnalysisDecode, VideoStreamDecoder.FilesInAllWorkers));
	}

	/// <summary>
	/// A broken file can take a process down that decodes it natively, so this is on by default only where
	/// workers can do it: in the GUI, the CLI and the web app, which call this method first thing.
	/// </summary>
	[Fact]
	public void NativeDecoding_IsOnByDefault_WhereWorkersCanDoIt() {
		DecodeWorkerPool.ConfigureLauncher(null);
		Assert.False(new Settings().UseNativeFfmpegBinding);

		DecodeWorkerPool.ConfigureLauncher("vdf-worker-under-test");
		Assert.True(new Settings() is { UseNativeFfmpegBinding: true, IsolateNativeDecoding: true });
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void ApplyDecodeSettings_WithoutTheLibraries_LeavesItToTheProgram(bool isolate) {
		DecodeWorkerPool.ConfigureLauncher("vdf-worker-under-test");
		FFmpegHelper.TestOverrideLibrariesExist = false;

		FfmpegEngine.ApplyDecodeSettings(new Settings { UseNativeFfmpegBinding = true, IsolateNativeDecoding = isolate });

		Assert.Null(FfmpegEngine.DecodeWorkers);
		Assert.False(FfmpegEngine.UseNativeBinding);
	}

	[Fact]
	public void ApplyDecodeSettings_IsolatesNativeDecoding_OnlyWhenWorkersCanStart() {
		FFmpegHelper.TestOverrideLibrariesExist = true;
		var settings = new Settings { UseNativeFfmpegBinding = true, IsolateNativeDecoding = true };

		DecodeWorkerPool.ConfigureLauncher(null); // frontend without worker support (tests, other hosts)
		FfmpegEngine.ApplyDecodeSettings(settings);
		Assert.Null(FfmpegEngine.DecodeWorkers);
		Assert.True(FfmpegEngine.UseNativeBinding);

		DecodeWorkerPool.ConfigureLauncher("vdf-worker-under-test");
		FfmpegEngine.ApplyDecodeSettings(settings);
		Assert.NotNull(FfmpegEngine.DecodeWorkers);
		Assert.False(FfmpegEngine.UseNativeBinding); // nothing native runs in this process

		settings.IsolateNativeDecoding = false;
		FfmpegEngine.ApplyDecodeSettings(settings);
		Assert.Null(FfmpegEngine.DecodeWorkers);
		Assert.True(FfmpegEngine.UseNativeBinding);

		settings.UseNativeFfmpegBinding = false;
		settings.IsolateNativeDecoding = true;
		FfmpegEngine.ApplyDecodeSettings(settings);
		Assert.Null(FfmpegEngine.DecodeWorkers);
		Assert.False(FfmpegEngine.UseNativeBinding);
	}

	[Fact]
	public void ApplyDecodeSettings_CarriesTheOtherDecodeSettings() {
		var settings = new Settings {
			HardwareAccelerationMode = FFHardwareAccelerationMode.cuda,
			CustomFFArguments = "-vf eq=gamma=1.1",
			FastAnalysisDecode = false,
		};
		FfmpegEngine.ApplyDecodeSettings(settings);
		Assert.Equal(FFHardwareAccelerationMode.cuda, FfmpegEngine.HardwareAccelerationMode);
		Assert.Equal("-vf eq=gamma=1.1", FfmpegEngine.CustomFFArguments);
		Assert.False(FfmpegEngine.FastAnalysisDecode);
	}
}
