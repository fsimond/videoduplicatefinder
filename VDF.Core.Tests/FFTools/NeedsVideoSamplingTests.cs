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

using VDF.Core.AI;
using VDF.Core.FFTools;

namespace VDF.Core.Tests.FFTools;

// The scan writes crash-journal breadcrumbs (two file writes) only around sampling that
// actually decodes. NeedsVideoSampling is that gate: it must be false for a fully cached
// entry and true whenever GetGrayBytesFromVideo would open the file.
public class NeedsVideoSamplingTests {
	static readonly List<float> Positions = ScanEngine.BuildSamplePositions(3);

	static FileEntry Entry() => new() {
		_Path = Path.Combine(Path.GetTempPath(), "vdf-sampling-" + Guid.NewGuid().ToString("N") + ".mp4"),
		mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(100) },
	};

	static void CacheAll(FileEntry entry) {
		foreach (float p in Positions)
			entry.grayBytes[entry.GetGrayBytesIndex(p, 0)] = new byte[32 * 32];
	}

	sealed class Sink(bool wants) : IEmbeddingFrameSink {
		public bool WantsEmbedding(FileEntry entry, double positionKey) => wants;
		public void SubmitFrame(FileEntry entry, double positionKey, byte[] rgb224) { }
	}

	[Fact]
	public void FullyCachedEntry_NeedsNoDecode() {
		var entry = Entry();
		CacheAll(entry);
		Assert.False(FfmpegEngine.NeedsVideoSampling(entry, Positions, 0, null));
		Assert.False(FfmpegEngine.NeedsVideoSampling(entry, Positions, 0, new Sink(false)));
	}

	[Fact]
	public void StoredFailureCountsAsSampled() {
		// A stored null means "sampled and failed"; the sampler does not retry it either.
		var entry = Entry();
		CacheAll(entry);
		entry.grayBytes[entry.GetGrayBytesIndex(Positions[1], 0)] = null;
		Assert.False(FfmpegEngine.NeedsVideoSampling(entry, Positions, 0, null));
	}

	[Fact]
	public void MissingPosition_NeedsDecode() {
		var entry = Entry();
		CacheAll(entry);
		entry.grayBytes.Remove(entry.GetGrayBytesIndex(Positions[2], 0));
		Assert.True(FfmpegEngine.NeedsVideoSampling(entry, Positions, 0, null));
	}

	[Fact]
	public void WantedEmbedding_NeedsDecodeEvenWhenGrayIsCached() {
		var entry = Entry();
		CacheAll(entry);
		Assert.True(FfmpegEngine.NeedsVideoSampling(entry, Positions, 0, new Sink(true)));
	}

	[Fact]
	public void MaxSamplingDurationChangesTheKeys() {
		// Cached under the full duration; a sampling cap moves every position key.
		var entry = Entry();
		CacheAll(entry);
		Assert.True(FfmpegEngine.NeedsVideoSampling(entry, Positions, 30, null));
	}

	[Fact]
	public void VideoEndingJustBeforeAFullSecond_NeedsTheSamplesForThatLengthOnce() {
		var entry = Entry();
		entry.mediaInfo!.SetDuration(100.9);
		CacheAll(entry);
		Assert.True(FfmpegEngine.NeedsVideoSampling(entry, Positions, 0, null));

		FileEntry next = entry.ForNextFullSecond(0)!;
		CacheAll(next);
		next.grayBytes[next.GetGrayBytesIndex(Positions[2], 0)] = null; // tried, but not readable
		Assert.False(FfmpegEngine.NeedsVideoSampling(entry, Positions, 0, null));
	}
}
