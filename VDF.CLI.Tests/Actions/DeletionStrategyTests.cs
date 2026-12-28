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

using System.Text.Json;
using VDF.CLI.Actions;
using VDF.Core;
using VDF.Core.ViewModels;

namespace VDF.CLI.Tests.Actions;

public class DeletionStrategyTests {
	static DuplicateItem MakeItem(Guid groupId, long size, float similarity = 100f,
		double durationSeconds = 60, int frameSizeInt = 1920, decimal bitRateKbs = 5000,
		bool isBestBitRate = false, bool isBestFrameSize = false) {
		// Use JSON deserialization to set private-setter properties via [JsonInclude]
		var json = JsonSerializer.Serialize(new {
			GroupId = groupId,
			SizeLong = size,
			Similarity = similarity,
			Duration = TimeSpan.FromSeconds(durationSeconds),
			FrameSizeInt = frameSizeInt,
			BitRateKbs = bitRateKbs,
			IsBestBitRateKbs = isBestBitRate,
			IsBestFrameSize = isBestFrameSize,
			Path = $"/test/{Guid.NewGuid():N}.mp4",
			Folder = "/test",
			IsImage = false,
			Flags = 0,
			Fps = 30.0f,
			DateCreated = DateTime.UtcNow,
			HdrFormat = "",
			PartialClipOffset = TimeSpan.Zero,
			ThumbnailTimestamps = new List<TimeSpan>()
		});
		return JsonSerializer.Deserialize<DuplicateItem>(json)!;
	}

	static readonly Guid Group1 = Guid.NewGuid();
	static readonly Guid Group2 = Guid.NewGuid();

	[Fact]
	public void SelectForDeletion_SmallestFile_KeepsLargestFile() {
		var items = new List<DuplicateItem> {
			MakeItem(Group1, size: 1000),
			MakeItem(Group1, size: 5000),
			MakeItem(Group1, size: 3000),
		};

		var toDelete = DeletionStrategy.SelectForDeletion(items, Strategy.SmallestFile);

		Assert.Equal(2, toDelete.Count);
		Assert.DoesNotContain(toDelete, d => d.SizeLong == 5000);
		Assert.Contains(toDelete, d => d.SizeLong == 1000);
		Assert.Contains(toDelete, d => d.SizeLong == 3000);
	}

	[Fact]
	public void SelectForDeletion_ShortestDuration_KeepsLongestDuration() {
		var items = new List<DuplicateItem> {
			MakeItem(Group1, size: 1000, durationSeconds: 30),
			MakeItem(Group1, size: 1000, durationSeconds: 120),
			MakeItem(Group1, size: 1000, durationSeconds: 60),
		};

		var toDelete = DeletionStrategy.SelectForDeletion(items, Strategy.ShortestDuration);

		Assert.Equal(2, toDelete.Count);
		Assert.DoesNotContain(toDelete, d => d.Duration == TimeSpan.FromSeconds(120));
	}

	[Fact]
	public void SelectForDeletion_WorstResolution_KeepsHighestResolution() {
		var items = new List<DuplicateItem> {
			MakeItem(Group1, size: 1000, frameSizeInt: 1280),
			MakeItem(Group1, size: 1000, frameSizeInt: 3840),
			MakeItem(Group1, size: 1000, frameSizeInt: 1920),
		};

		var toDelete = DeletionStrategy.SelectForDeletion(items, Strategy.WorstResolution);

		Assert.Equal(2, toDelete.Count);
		Assert.DoesNotContain(toDelete, d => d.FrameSizeInt == 3840);
	}

	[Fact]
	public void SelectForDeletion_MixedGroup_KeepsAFullLengthCopy() {
		var source = MakeItem(Group1, size: 1000, durationSeconds: 30, frameSizeInt: 240);
		var copy = MakeItem(Group1, size: 1001, durationSeconds: 30, frameSizeInt: 240);
		var clip = MakeItem(Group1, size: 5000, durationSeconds: 9, frameSizeInt: 480);
		clip.Flags = DuplicateFlags.PartialClip;

		var toDelete = DeletionStrategy.SelectForDeletion(new[] { source, copy, clip }, Strategy.WorstResolution);

		Assert.Equal(2, toDelete.Count);
		Assert.DoesNotContain(source, toDelete);
		Assert.Contains(copy, toDelete);
		Assert.Contains(clip, toDelete);
	}

	/// <summary>A file that cannot be read in places can still have the best values of its group.</summary>
	[Theory]
	[InlineData(Strategy.LowestQuality)]
	[InlineData(Strategy.SmallestFile)]
	[InlineData(Strategy.ShortestDuration)]
	[InlineData(Strategy.WorstResolution)]
	[InlineData(Strategy.HundredPercentOnly)]
	public void SelectForDeletion_DamagedFile_IsNotKeptInPlaceOfACompleteOne(Strategy strategy) {
		var damaged = MakeItem(Group1, size: 9000, durationSeconds: 90, frameSizeInt: 3840, bitRateKbs: 9000);
		damaged.Flags = DuplicateFlags.Incomplete;
		var good = MakeItem(Group1, size: 1000);

		foreach (var items in new[] { new[] { damaged, good }, [good, damaged] })
			Assert.Equal([damaged], DeletionStrategy.SelectForDeletion(items, strategy));
	}

	/// <summary>A group can contain a file that matches only some of the others. It can be the only copy of another video.</summary>
	[Theory]
	[InlineData(Strategy.LowestQuality)]
	[InlineData(Strategy.SmallestFile)]
	[InlineData(Strategy.ShortestDuration)]
	[InlineData(Strategy.WorstResolution)]
	[InlineData(Strategy.HundredPercentOnly)]
	public void SelectForDeletion_FileThatDoesNotMatchTheKeptOne_Stays(Strategy strategy) {
		var best = MakeItem(Group1, size: 9000, durationSeconds: 90, frameSizeInt: 3840, bitRateKbs: 9000);
		var copy = MakeItem(Group1, size: 2000);
		var other = MakeItem(Group1, size: 1000);
		(best.NumberInGroup, copy.NumberInGroup, other.NumberInGroup) = (1, 2, 3);
		other.MatchesOnly = [2];

		foreach (var items in new[] { new[] { best, copy, other }, [other, copy, best], [copy, other, best] })
			Assert.Equal([copy], DeletionStrategy.SelectForDeletion(items, strategy));

		// It also stays as a clip of a film in another group.
		var film = MakeItem(Group2, size: 9000, durationSeconds: 90);
		var clipOfFilm = MakeItem(Group2, size: 1000);
		clipOfFilm.Path = other.Path;
		clipOfFilm.Flags = DuplicateFlags.PartialClip;
		foreach (var items in new[] { new[] { best, copy, other, film, clipOfFilm }, [film, clipOfFilm, best, copy, other] })
			Assert.Equal([copy], DeletionStrategy.SelectForDeletion(items, strategy));
	}

	// The copy of a clip is in a group with the other copy, and in one with the film the clip is from.
	[Fact]
	public void SelectForDeletion_FileKeptInOneGroup_IsNotDeletedInAnother() {
		var clip = MakeItem(Group1, size: 2000, durationSeconds: 9);
		var copy = MakeItem(Group1, size: 1000, durationSeconds: 9);
		var film = MakeItem(Group2, size: 9000, durationSeconds: 90);
		var clipOfFilm = MakeItem(Group2, size: 2000, durationSeconds: 9);
		clipOfFilm.Path = clip.Path;
		clipOfFilm.Flags = DuplicateFlags.PartialClip;

		foreach (var items in new[] { new[] { clip, copy, film, clipOfFilm }, [film, clipOfFilm, copy, clip] })
			Assert.Equal([copy], DeletionStrategy.SelectForDeletion(items, Strategy.SmallestFile));
	}

	[Fact]
	public void SelectForDeletion_SingleItemGroup_NothingToDelete() {
		var items = new List<DuplicateItem> {
			MakeItem(Group1, size: 1000),
		};

		var toDelete = DeletionStrategy.SelectForDeletion(items, Strategy.SmallestFile);

		Assert.Empty(toDelete);
	}

	[Fact]
	public void SelectForDeletion_HundredPercentOnly_SkipsMixedSimilarity() {
		var items = new List<DuplicateItem> {
			MakeItem(Group1, size: 1000, similarity: 100f),
			MakeItem(Group1, size: 5000, similarity: 95f), // not 100%
		};

		var toDelete = DeletionStrategy.SelectForDeletion(items, Strategy.HundredPercentOnly);

		Assert.Empty(toDelete);
	}

	[Fact]
	public void SelectForDeletion_HundredPercentOnly_IncludesAllHundredPercent() {
		var items = new List<DuplicateItem> {
			MakeItem(Group1, size: 1000, similarity: 100f),
			MakeItem(Group1, size: 5000, similarity: 100f),
		};

		var toDelete = DeletionStrategy.SelectForDeletion(items, Strategy.HundredPercentOnly);

		Assert.Single(toDelete);
		Assert.Equal(1000, toDelete[0].SizeLong); // smaller file deleted, larger kept
	}

	[Fact]
	public void SelectForDeletion_LowestQuality_KeepsBestBitRate() {
		var items = new List<DuplicateItem> {
			MakeItem(Group1, size: 1000, isBestBitRate: true),
			MakeItem(Group1, size: 5000, isBestBitRate: false),
		};

		var toDelete = DeletionStrategy.SelectForDeletion(items, Strategy.LowestQuality);

		Assert.Single(toDelete);
		Assert.Equal(5000, toDelete[0].SizeLong); // the non-best item is deleted
	}

	[Fact]
	public void SelectForDeletion_MultipleGroups_ProcessesSeparately() {
		var items = new List<DuplicateItem> {
			MakeItem(Group1, size: 1000),
			MakeItem(Group1, size: 5000),
			MakeItem(Group2, size: 2000),
			MakeItem(Group2, size: 8000),
		};

		var toDelete = DeletionStrategy.SelectForDeletion(items, Strategy.SmallestFile);

		Assert.Equal(2, toDelete.Count);
		Assert.Contains(toDelete, d => d.SizeLong == 1000);
		Assert.Contains(toDelete, d => d.SizeLong == 2000);
	}
}
