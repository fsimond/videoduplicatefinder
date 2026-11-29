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
// With "compare horizontally flipped" on, an original and two mirrored copies are one group.
// The pair search found every pair, but the checks that decide group membership (does a new
// member match the group's representative, and the daisy-chain validation afterwards)
// compared in the normal orientation only, so the original and its mirrored copies could not
// stay together.

using VDF.Core.Utils;

namespace VDF.Core.Tests;

[Collection("DatabaseUtils")] // ScanForDuplicates reads the shared static database
public sealed class FlippedGroupingTests : IDisposable {

	readonly List<FileEntry> added = new();
	readonly string dir = Path.Combine(Path.GetTempPath(), "vdf-flip-" + Guid.NewGuid().ToString("N"));
	long nextSize = 1000;

	public void Dispose() {
		foreach (var e in added)
			DatabaseUtils.Database.Remove(e);
	}

	/// <summary>Dark on the left, bright on the right: its mirror image is far from it.</summary>
	static byte[] Gradient(int shift = 0) {
		var frame = new byte[GrayBytesUtils.Side * GrayBytesUtils.Side];
		for (int y = 0; y < GrayBytesUtils.Side; y++)
			for (int x = 0; x < GrayBytesUtils.Side; x++)
				frame[y * GrayBytesUtils.Side + x] = (byte)Math.Clamp(16 + x * 7 + shift, 0, 255);
		return frame;
	}

	FileEntry AddVideo(string name, byte[] frame) {
		var entry = new FileEntry {
			_Path = Path.Combine(dir, name),
			Folder = dir,
			FileSize = nextSize++, // distinct sizes: never treated as hard links
			invalid = false,
			IsImage = false,
			mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(100) },
		};
		entry.grayBytes[entry.GetGrayBytesIndex(0.5f)] = frame;
		DatabaseUtils.Database.Add(entry);
		added.Add(entry);
		return entry;
	}

	static ScanEngine NewEngine(bool flipped = true) {
		var engine = new ScanEngine();
		engine.Settings.ThumbnailCount = 1;
		engine.positionList.Add(0.5f);
		engine.Settings.Percent = 95f;
		engine.Settings.CompareHorizontallyFlipped = flipped;
		engine.ElapsedTimer.Start();
		return engine;
	}

	[Fact]
	public void MirroredCopies_AreFlippedDifferentWithoutTheFlipCompare() {
		AddVideo("original.mp4", Gradient());
		AddVideo("mirror-1.mp4", GrayBytesUtils.FlipGrayScale(Gradient()));
		var engine = NewEngine(flipped: false);

		engine.ScanForDuplicates();

		Assert.Empty(engine.Duplicates); // test setup: the frame is clearly asymmetric
	}

	[Fact]
	public void OriginalAndTwoMirroredCopies_FormOneGroup() {
		var original = AddVideo("original.mp4", Gradient());
		var mirror1 = AddVideo("mirror-1.mp4", GrayBytesUtils.FlipGrayScale(Gradient()));
		var mirror2 = AddVideo("mirror-2.mp4", GrayBytesUtils.FlipGrayScale(Gradient(shift: 1)));
		var engine = NewEngine();

		engine.ScanForDuplicates();

		Assert.Equal(3, engine.Duplicates.Count);
		Assert.Single(engine.Duplicates.Select(d => d.GroupId).Distinct());
		Assert.Contains(engine.Duplicates, d => d.Path == original.Path);
		Assert.Contains(engine.Duplicates, d => d.Path == mirror1.Path);
		Assert.Contains(engine.Duplicates, d => d.Path == mirror2.Path);
	}

	[Fact]
	public void TwoOriginalsAndTwoMirroredCopies_FormOneGroup() {
		AddVideo("original-1.mp4", Gradient());
		AddVideo("original-2.mp4", Gradient(shift: 1));
		AddVideo("mirror-1.mp4", GrayBytesUtils.FlipGrayScale(Gradient()));
		AddVideo("mirror-2.mp4", GrayBytesUtils.FlipGrayScale(Gradient(shift: 2)));
		var engine = NewEngine();

		engine.ScanForDuplicates();

		Assert.Equal(4, engine.Duplicates.Count);
		Assert.Single(engine.Duplicates.Select(d => d.GroupId).Distinct());
	}

	/// <summary>The validation still splits real daisy chains: unrelated frames do not join.</summary>
	[Fact]
	public void UnrelatedVideo_StaysOut() {
		AddVideo("original.mp4", Gradient());
		AddVideo("mirror-1.mp4", GrayBytesUtils.FlipGrayScale(Gradient()));
		var unrelated = new byte[GrayBytesUtils.Side * GrayBytesUtils.Side];
		for (int i = 0; i < unrelated.Length; i++)
			unrelated[i] = (byte)((i * 37) % 251);
		var other = AddVideo("other.mp4", unrelated);
		var engine = NewEngine();

		engine.ScanForDuplicates();

		Assert.Equal(2, engine.Duplicates.Count);
		Assert.DoesNotContain(engine.Duplicates, d => d.Path == other.Path);
	}
}
