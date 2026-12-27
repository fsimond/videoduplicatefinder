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

namespace VDF.Core.Tests;

/// <summary>
/// What a file keeps from a scan that could not read its frames: nothing that lasts when FFmpeg
/// only ran out of time, and a mark that later scans go by when the file itself failed.
/// </summary>
[Collection("FfmpegEngineStatics")] // switches FfmpegEngine.UseNativeBinding
public sealed class SamplingFailedTests : IDisposable {
	const EntryFlags None = 0;
	const EntryFlags OutOfTime = EntryFlags.SamplingFailed;
	const EntryFlags Failed = EntryFlags.SamplingFailed | EntryFlags.ThumbnailError;
	const EntryFlags OldMark = EntryFlags.ThumbnailError; // all that older versions stored

	readonly bool useNativeBinding = FfmpegEngine.UseNativeBinding;

	public void Dispose() => FfmpegEngine.UseNativeBinding = useNativeBinding;

	static FileEntry Entry(EntryFlags flags) => new() { _Path = Path.Combine(Path.GetTempPath(), "clip.mp4"), Flags = flags };

	[Theory]
	[InlineData(None, true, OutOfTime)]
	[InlineData(OutOfTime, true, Failed)] // the second scan in a row
	[InlineData(OldMark, true, Failed)]
	[InlineData(None, false, Failed)]
	[InlineData(OutOfTime, false, Failed)]
	public void MarkSamplingFailed_OnlyOneTimeoutIsForgiven(EntryFlags before, bool timedOut, EntryFlags after) {
		var entry = Entry(before | EntryFlags.SilentAudioTrack);

		entry.MarkSamplingFailed(timedOut);

		Assert.Equal(after | EntryFlags.SilentAudioTrack, entry.Flags);
	}

	[Theory]
	[InlineData(None, false, false, false)]
	[InlineData(OutOfTime, false, false, false)]
	[InlineData(OutOfTime, false, true, false)]
	[InlineData(Failed, false, false, true)]
	[InlineData(Failed, false, true, true)]
	[InlineData(Failed, true, false, false)]
	// Older versions marked healthy files too, so their marks get one more try. Not when decoding
	// runs inside VDF, though: there the file may be one that crashed it.
	[InlineData(OldMark, false, false, false)]
	[InlineData(OldMark, false, true, true)]
	[InlineData(OldMark, true, true, false)]
	public void SkipsFailedSampling_GoesByTheMark(EntryFlags flags, bool alwaysRetry, bool nativeInsideVdf, bool skips) {
		FfmpegEngine.UseNativeBinding = nativeInsideVdf;
		Assert.Equal(skips, ScanEngine.SkipsFailedSampling(Entry(flags), alwaysRetry));
	}

	[Fact]
	public void EveryFlagHasItsOwnBit_AndAnySeesIt() {
		var single = Enum.GetValues<EntryFlags>().Where(f => int.PopCount((int)f) == 1).ToList();

		Assert.Contains(EntryFlags.SamplingFailed, single);
		Assert.Equal(single.Count, single.Select(f => (int)f).Distinct().Count());
		Assert.All(single, f => Assert.True(f.Any(f), $"{f} is the sign bit, which Any() does not see"));
	}
}
