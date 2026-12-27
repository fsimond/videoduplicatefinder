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

using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.Core.Tests;

/// <summary>
/// Every command that marks "all but the best" keeps a file that is there. The best copy could be on a drive
/// that is not connected, or gone, and the only one left got marked.
/// </summary>
public class PickAvailableTests {
	static DuplicateItem Item(string path, long size, bool clip = false) =>
		new() { Path = path, SizeLong = size, Flags = clip ? DuplicateFlags.PartialClip : DuplicateFlags.None };

	static string? Keep(DuplicateItem[] items, params string[] onDisk) =>
		QualityRanker.PickAvailable(items, item => item, candidates => candidates.MaxBy(item => item.SizeLong)!, onDisk.Contains)?.Path;

	[Fact]
	public void TheBestFileThatIsThere_IsKept() {
		DuplicateItem[] items = [Item("small", 1), Item("best", 3), Item("good", 2)];

		Assert.Equal("best", Keep(items, "small", "best", "good"));
		Assert.Equal("good", Keep(items, "small", "good"));
		Assert.Equal("small", Keep(items, "small"));
	}

	[Fact]
	public void WhenNoFileIsLeft_TheBestEntryIsKept() =>
		Assert.Equal("best", Keep([Item("small", 1), Item("best", 3)]));

	[Fact]
	public void AClip_IsNotKeptInPlaceOfTheWholeVideo() {
		DuplicateItem[] items = [Item("clip", 9, clip: true), Item("film", 3), Item("copy", 2)];

		Assert.Equal("film", Keep(items, "clip", "film", "copy"));
		Assert.Equal("copy", Keep(items, "clip", "copy"));
		// Only the clip is left, and it cannot replace the film: hands off the group.
		Assert.Null(Keep(items, "clip"));
	}

	[Fact]
	public void AGroupOfClips_KeepsTheBestClip() {
		DuplicateItem[] items = [Item("clip", 1, clip: true), Item("better clip", 2, clip: true)];

		Assert.Equal("better clip", Keep(items, "clip", "better clip"));
		Assert.Equal("clip", Keep(items, "clip"));
	}
}
