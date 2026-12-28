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

using VDF.CLI.Actions;
using VDF.CLI.Commands;
using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.CLI.Tests.Commands;

/// <summary>
/// "mark --delete" works on a results file that can be weeks old. It deleted the last copy when the better one
/// had been removed or its drive was not connected.
/// </summary>
public sealed class MarkDeletionTests : IDisposable {
	readonly string dir = Directory.CreateTempSubdirectory("vdf-mark-").FullName;
	readonly Guid group = Guid.NewGuid();

	public void Dispose() => Directory.Delete(dir, recursive: true);

	DuplicateItem Item(string name, long size, bool onDisk = true) {
		string path = Path.Combine(dir, name);
		if (onDisk)
			File.WriteAllText(path, name);
		return new() { Path = path, GroupId = group, SizeLong = size, Similarity = 100f };
	}

	static Task<int> Delete(DuplicateItem[] all, DuplicateItem[] marked, DiskDeletion.FileOperations? files = null, bool permanent = true, bool dryRun = false) =>
		MarkCommand.ExecuteDeletion(all, marked, dryRun, permanent, files, countdown: 0);

	string[] Left => Directory.GetFiles(dir).Select(f => Path.GetFileName(f)!).Order().ToArray();

	[Theory]
	[InlineData(Strategy.LowestQuality)]
	[InlineData(Strategy.SmallestFile)]
	[InlineData(Strategy.ShortestDuration)]
	[InlineData(Strategy.WorstResolution)]
	[InlineData(Strategy.HundredPercentOnly)]
	public void TheFileToKeep_IsOneThatIsThere(Strategy strategy) {
		DuplicateItem best = Item("best.mp4", 3, onDisk: false), good = Item("good.mp4", 2), small = Item("small.mp4", 1);

		var marked = DeletionStrategy.SelectForDeletion([small, best, good], strategy);

		Assert.Equal(2, marked.Count);
		Assert.Contains(best, marked);
	}

	[Fact]
	public async Task WithoutTheKeptFile_NothingIsDeleted_AndTheExitCodeTells() {
		DuplicateItem kept = Item("kept.mp4", 2, onDisk: false), last = Item("last.mp4", 1);

		Assert.Equal(1, await Delete([kept, last], [last]));
		Assert.Equal(["last.mp4"], Left);
	}

	[Fact]
	public async Task WithTheKeptFile_TheOthersAreDeleted_AndMissingOnesAreNoFailure() {
		DuplicateItem kept = Item("kept.mp4", 3), copy = Item("copy.mp4", 2), gone = Item("gone.mp4", 1, onDisk: false);

		Assert.Equal(0, await Delete([kept, copy, gone], [copy, gone], dryRun: true));
		Assert.Equal(["copy.mp4", "kept.mp4"], Left);

		Assert.Equal(0, await Delete([kept, copy, gone], [copy, gone]));
		Assert.Equal(["kept.mp4"], Left);
	}

	/// <summary>Another file of the group that is still there is no reason to delete a file when the two do not match.</summary>
	[Fact]
	public async Task WithoutAMatchingFile_NothingIsDeleted() {
		DuplicateItem kept = Item("kept.mp4", 3, onDisk: false), copy = Item("copy.mp4", 2), other = Item("other.mp4", 1);
		(kept.NumberInGroup, copy.NumberInGroup, other.NumberInGroup) = (1, 2, 3);
		other.MatchesOnly = [1];

		Assert.Equal(1, await Delete([kept, copy, other], [copy]));
		Assert.Equal(["copy.mp4", "other.mp4"], Left);

		File.WriteAllText(kept.Path, "is back");
		Assert.Equal(0, await Delete([kept, copy, other], [copy]));
		Assert.Equal(["kept.mp4", "other.mp4"], Left);
	}

	[Fact]
	public void CountWithoutMatch_DoesNotCountFilesThatStayForAnotherReason() {
		DuplicateItem kept = Item("kept.mp4", 4), copy = Item("copy.mp4", 3), other = Item("other.mp4", 2), keptInAnotherGroup = Item("clip.mp4", 1);
		(kept.NumberInGroup, copy.NumberInGroup, other.NumberInGroup, keptInAnotherGroup.NumberInGroup) = (1, 2, 3, 4);
		other.MatchesOnly = [2];
		int Count(params DuplicateItem[] staying) => MarkCommand.CountWithoutMatch([copy], staying.ToLookup(item => item.GroupId));

		Assert.Equal(1, Count(kept, other));
		Assert.Equal(1, Count(kept, other, keptInAnotherGroup));
		Assert.Equal(0, Count(kept, keptInAnotherGroup));
		Assert.Equal(0, Count());
	}

	[Fact]
	public async Task WithoutATrash_TheFileStays() {
		DuplicateItem kept = Item("kept.mp4", 2), copy = Item("copy.mp4", 1);
		var withoutTrash = DiskDeletion.FileOperations.Real with {
			MoveToTrash = paths => paths.Select(_ => new Trash.Result(Trash.Status.NoTrash)).ToList(),
			Delete = path => throw new InvalidOperationException("deleted for good without being asked to")
		};

		Assert.Equal(1, await Delete([kept, copy], [copy], withoutTrash, permanent: false));
		Assert.Equal(["copy.mp4", "kept.mp4"], Left);
	}
}
