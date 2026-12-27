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
	static DuplicateItem Item(string path, long size, bool clip = false, bool incomplete = false) => new() {
		Path = path, SizeLong = size,
		Flags = (clip ? DuplicateFlags.PartialClip : DuplicateFlags.None) | (incomplete ? DuplicateFlags.Incomplete : DuplicateFlags.None),
	};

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

	/// <summary>A file that cannot be read in places can still be the largest, and its header can promise the best quality.</summary>
	[Fact]
	public void ADamagedFile_IsKeptOnlyWhenThereIsNoOther() {
		DuplicateItem[] items = [Item("damaged", 9, incomplete: true), Item("best", 3), Item("good", 2), Item("damaged too", 1, incomplete: true)];

		Assert.Equal("best", Keep(items, "damaged", "best", "good", "damaged too"));
		Assert.Equal("good", Keep(items, "damaged", "good"));
		Assert.Equal("damaged", Keep(items, "damaged", "damaged too"));
		Assert.Equal("damaged too", Keep(items, "damaged too"));
		Assert.Equal("best", Keep(items));
	}

	[Fact]
	public void ADamagedVideo_IsNotKeptInPlaceOfAClip() {
		DuplicateItem[] items = [Item("film", 9, incomplete: true), Item("clip", 1, clip: true)];

		// The clip may show the very part that is missing from the film.
		Assert.Null(Keep(items, "film", "clip"));
		Assert.Null(Keep(items, "clip"));
		Assert.Equal("film", Keep(items, "film"));
		Assert.Equal("film", Keep([Item("film", 9, incomplete: true), Item("clip", 1, clip: true, incomplete: true)], "film", "clip"));
		Assert.Equal("copy", Keep([.. items, Item("copy", 2)], "film", "clip", "copy"));
	}
}
