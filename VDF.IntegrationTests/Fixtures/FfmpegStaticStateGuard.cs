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

using VDF.Core.FFTools;

namespace VDF.IntegrationTests.Fixtures;

/// <summary>
/// Snapshots and restores FfmpegEngine static fields so tests don't leak state.
/// </summary>
sealed class FfmpegStaticStateGuard : IDisposable {
	readonly bool _useNativeBinding;
	readonly FFHardwareAccelerationMode _hwMode;
	readonly string _customArgs;
	readonly bool _fastAnalysisDecode;
	readonly VDF.Core.FFTools.DecodeWorker.DecodeWorkerPool? _decodeWorkers;
	readonly (int Run, int Retry) _timeLimits;

	public FfmpegStaticStateGuard() {
		_useNativeBinding = FfmpegEngine.UseNativeBinding;
		_hwMode = FfmpegEngine.HardwareAccelerationMode;
		_customArgs = FfmpegEngine.CustomFFArguments;
		_fastAnalysisDecode = FfmpegEngine.FastAnalysisDecode;
		_decodeWorkers = FfmpegEngine.DecodeWorkers;
		_timeLimits = (FFToolsUtils.FileRunTimeoutMs, FFToolsUtils.FileRetryTimeoutMs);
	}

	public void Dispose() {
		FfmpegEngine.UseNativeBinding = _useNativeBinding;
		FfmpegEngine.HardwareAccelerationMode = _hwMode;
		FfmpegEngine.CustomFFArguments = _customArgs;
		FfmpegEngine.FastAnalysisDecode = _fastAnalysisDecode;
		FfmpegEngine.DecodeWorkers = _decodeWorkers;
		(FFToolsUtils.FileRunTimeoutMs, FFToolsUtils.FileRetryTimeoutMs) = _timeLimits;
		VDF.Core.FFTools.FFmpegNative.FFmpegHelper.TestOverrideLibrariesExist = null;
	}
}
