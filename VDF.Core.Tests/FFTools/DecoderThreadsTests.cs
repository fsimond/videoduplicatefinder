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

using VDF.Core.FFTools.FFmpegNative;

namespace VDF.Core.Tests.FFTools;

public class DecoderThreadsTests {
	[Theory]
	// Alone, a file gets the whole processor, as far as its picture is large enough to keep it busy.
	[InlineData(1, 320, 240, 12, 4)]
	[InlineData(1, 640, 360, 12, 6)]
	[InlineData(1, 1920, 1080, 12, 12)]
	[InlineData(1, 3840, 2160, 64, 16)]
	// Files that are read at the same time share it.
	[InlineData(2, 1920, 1080, 12, 6)]
	[InlineData(2, 640, 360, 24, 6)]
	[InlineData(5, 1920, 1080, 12, 2)]
	[InlineData(12, 3840, 2160, 12, 1)]
	[InlineData(40, 3840, 2160, 12, 1)]
	// Some files only tell the size with their first picture.
	[InlineData(1, 0, 0, 12, 4)]
	[InlineData(0, 0, 0, 1, 1)]
	public void ThreadsFor_SharesTheProcessor(int filesAtOnce, int width, int height, int processors, int expected) =>
		Assert.Equal(expected, VideoStreamDecoder.ThreadsFor(filesAtOnce, width, height, processors));
}
