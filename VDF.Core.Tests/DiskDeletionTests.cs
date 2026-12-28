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
using static VDF.Core.Utils.DiskDeletion;

namespace VDF.Core.Tests;

/// <summary>
/// Deleting files and replacing them with links, the same code for GUI, web app and command line. Whatever
/// cannot be done the way it was asked for has to leave the file where it is.
/// </summary>
public class DiskDeletionTests {
	/// <summary>A disk in memory.</summary>
	sealed class FakeDisk(params string[] files) {
		public readonly HashSet<string> Files = new(files);
		public readonly List<string> Log = new();
		public Func<string, Trash.Status> TrashAnswer = _ => Trash.Status.Moved;
		public Action<string> OnDelete = _ => { };
		/// <summary>Stay although the deletion reports success.</summary>
		public readonly HashSet<string> Stuck = new();
		/// <summary>Pairs of paths that lead to one file.</summary>
		public readonly HashSet<(string, string)> SameFile = new();

		void Remove(string path) {
			if (!Stuck.Contains(path))
				Files.Remove(path);
		}

		public FileOperations Operations => new(
			Files.Contains,
			path => {
				Log.Add($"delete {path}");
				OnDelete(path);
				Remove(path);
			},
			paths => {
				Log.Add($"trash {string.Join(" ", paths)}");
				return paths.Select(path => {
					var status = TrashAnswer(path);
					if (status == Trash.Status.Moved)
						Remove(path);
					return new Trash.Result(status, status == Trash.Status.Failed ? "no permission" : null);
				}).ToList();
			},
			(path, kept, hard) => {
				Log.Add($"{(hard ? "hard" : "symbolic")} link {path} to {kept}");
				OnDelete(path);
			},
			(path, kept, mayWrite) => {
				Assert.True(mayWrite || Log.Count == 0);
				return Files.Contains(kept) && !SameFile.Contains((path, kept));
			});

		/// <summary>Runs over <paramref name="items"/>, for which <paramref name="kept"/> stay in the group.</summary>
		public string[] Run(Mode mode, string[] items, string[] kept, bool allowLastCopy = false, bool dryRun = false) {
			var results = new List<string>();
			DiskDeletion.Run(items, mode, path => path, _ => kept,
				(path, result) => results.Add($"{path} {result.Outcome}{(result.Message == null ? "" : ": " + result.Message)}"),
				allowLastCopy, dryRun, Operations);
			return results.ToArray();
		}
	}

	// ── What happens to a file ──────────────────────────────────────────
	// A 2000-file "Delete (permanent)" once removed every entry from the list while all files stayed on disk.

	[Theory]
	[InlineData(Mode.Permanently)]
	[InlineData(Mode.Trash)]
	[InlineData(Mode.HardLink)]
	internal void AFileThatIsNotThere_IsReportedAsMissing(Mode mode) {
		var disk = new FakeDisk("kept");

		Assert.Equal(["gone Missing"], disk.Run(mode, ["gone"], ["kept"]));
		Assert.Empty(disk.Log);
	}

	[Fact]
	public void Permanently_DoesNotAskTheTrash() {
		var disk = new FakeDisk("a", "b", "kept");

		Assert.Equal(["a Deleted", "b Deleted"], disk.Run(Mode.Permanently, ["a", "b"], ["kept"]));
		Assert.Equal(["delete a", "delete b"], disk.Log);
		Assert.Equal(["kept"], disk.Files);
	}

	[Fact]
	public void WithoutATrash_TheFileStaysAndNothingIsDeletedInstead() {
		var disk = new FakeDisk("network", "local", "kept") {
			TrashAnswer = path => path == "network" ? Trash.Status.NoTrash : Trash.Status.Moved
		};

		Assert.Equal(["network NoTrash", "local Deleted"], disk.Run(Mode.Trash, ["network", "local"], ["kept"]));
		Assert.Equal(["trash network local"], disk.Log);
		Assert.Contains("network", disk.Files);
	}

	[Theory]
	[InlineData(Mode.Permanently)]
	[InlineData(Mode.Trash)]
	internal void ADeletionThatLeavesTheFile_IsAFailure(Mode mode) {
		var disk = new FakeDisk("a", "kept");
		disk.Stuck.Add("a");

		Assert.StartsWith("a Failed: the file is still on disk", Assert.Single(disk.Run(mode, ["a"], ["kept"])));
	}

	[Fact]
	public void AFailure_KeepsItsReason_AndTheOthersGoOn() {
		var disk = new FakeDisk("a", "b", "kept") {
			OnDelete = path => { if (path == "a") throw new IOException("in use"); },
			TrashAnswer = path => path == "a" ? Trash.Status.Failed : Trash.Status.Moved
		};

		Assert.Equal(["a Failed: in use", "b Deleted"], disk.Run(Mode.Permanently, ["a", "b"], ["kept"]));
		disk.Files.Add("b");
		Assert.Equal(["a Failed: no permission", "b Deleted"], disk.Run(Mode.Trash, ["a", "b"], ["kept"]));
	}

	[Fact]
	public void ATrashThatThrows_LeavesTheFiles() {
		var disk = new FakeDisk("a", "b", "kept") { TrashAnswer = _ => throw new InvalidOperationException("no shell") };

		Assert.Equal(["a Failed: no shell", "b Failed: no shell"], disk.Run(Mode.Trash, ["a", "b"], ["kept"]));
		Assert.Equal(3, disk.Files.Count);
	}

	// Regression (#849 report): one shell call for the whole selection kept the overlay at "0/N" to the end.
	[Fact]
	public void TheTrash_GetsTheFilesInPortions_WithProgressInBetween() {
		var items = Enumerable.Range(0, 120).Select(i => $"f{i}").ToArray();
		var disk = new FakeDisk([.. items, "kept"]);
		disk.Files.Remove("f1"); // does not reach the shell
		var done = new List<int>();

		DiskDeletion.Run(items, Mode.Trash, path => path, _ => ["kept"], (_, _) => done.Add(disk.Log.Count), files: disk.Operations);

		Assert.Equal([49, 50, 20], disk.Log.Select(call => call.Split(' ').Length - 1));
		Assert.Equal(items.Select((_, i) => i / 50 + 1), done);
	}

	[Theory]
	[InlineData(Mode.Permanently)]
	[InlineData(Mode.Trash)]
	internal void AFileThatIsPartOfTwoGroups_IsDeletedInBoth(Mode mode) {
		var disk = new FakeDisk("clip", "kept");

		Assert.Equal(["clip Deleted", "clip Deleted"], disk.Run(mode, ["clip", "clip"], ["kept"]));
		Assert.Single(disk.Log);
	}

	// ── The last copy ───────────────────────────────────────────────────

	[Theory]
	[InlineData(Mode.Permanently)]
	[InlineData(Mode.Trash)]
	[InlineData(Mode.HardLink)]
	[InlineData(Mode.SymbolicLink)]
	internal void WhenNoneOfTheKeptFilesIsThere_TheFileStays(Mode mode) {
		var disk = new FakeDisk("a", "b");

		Assert.Equal(["a LastCopy", "b LastCopy"], disk.Run(mode, ["a", "b"], ["offline", "gone"]));
		Assert.Empty(disk.Log);
	}

	[Fact]
	public void TheSameFileUnderAnotherPath_IsNoOtherCopy() {
		var disk = new FakeDisk(@"D:\videos\a.mp4", @"\\pc\videos\a.mp4") {
			SameFile = { (@"D:\videos\a.mp4", @"\\pc\videos\a.mp4") }
		};

		Assert.Equal([@"D:\videos\a.mp4 LastCopy"], disk.Run(Mode.Permanently, [@"D:\videos\a.mp4"], [@"\\pc\videos\a.mp4"]));
		Assert.Empty(disk.Log);
	}

	[Fact]
	public void AKeptFileThatIsDeletedInTheSameRun_DoesNotCount() {
		// Marked in one group, kept in the other.
		var disk = new FakeDisk("a", "b");

		Assert.Equal(["a LastCopy", "b LastCopy"], disk.Run(Mode.Permanently, ["a", "b"], ["a", "b"]));
		Assert.Empty(disk.Log);
	}

	[Fact]
	public void TheKeptFile_IsLookedForAgainBeforeEveryDeletion() {
		var disk = new FakeDisk("a", "b", "kept");
		disk.OnDelete = _ => disk.Files.Remove("kept"); // its drive is pulled during the run

		Assert.Equal(["a Deleted", "b LastCopy"], disk.Run(Mode.Permanently, ["a", "b"], ["kept"]));
		Assert.Contains("b", disk.Files);
	}

	[Theory]
	[InlineData(Mode.Permanently)]
	[InlineData(Mode.Trash)]
	internal void AWholeGroup_AndALastCopyTheUserAgreedTo_AreDeleted(Mode mode) {
		var disk = new FakeDisk("a", "b", "c");

		Assert.Equal(["a Deleted", "b Deleted"], disk.Run(mode, ["a", "b"], []));
		Assert.Equal(["c Deleted"], disk.Run(mode, ["c"], ["offline"], allowLastCopy: true));
		Assert.Empty(disk.Files);
	}

	// ── Links ───────────────────────────────────────────────────────────

	[Fact]
	public void ALink_LeadsToTheFirstKeptFileThatIsThere() {
		var disk = new FakeDisk("a", "best", "other");

		Assert.Equal(["a Deleted"], disk.Run(Mode.HardLink, ["a"], ["offline", "best", "other"]));
		Assert.Equal(["a Deleted"], disk.Run(Mode.SymbolicLink, ["a"], ["other", "best"]));
		Assert.Equal(["hard link a to best", "symbolic link a to other"], disk.Log);
	}

	[Fact]
	public void ALink_IsNeverMadeWithoutAKeptFile() {
		var disk = new FakeDisk("a");

		Assert.StartsWith("a Failed: every file of the group is selected", Assert.Single(disk.Run(Mode.HardLink, ["a"], [])));
		Assert.Equal(["a LastCopy"], disk.Run(Mode.SymbolicLink, ["a"], ["offline"], allowLastCopy: true));
		Assert.Empty(disk.Log);
	}

	/// <summary>A group can contain files that match only some of the others.</summary>
	[Fact]
	public void KeptFiles_AreTheOnesThatMatch() {
		static DuplicateItem Item(string path, int number, params int[]? matchesOnly) => new() { Path = path, NumberInGroup = number, MatchesOnly = matchesOnly };
		DuplicateItem a = Item("a", 1, null), b = Item("b", 2, null), odd = Item("odd", 3, 2);
		string Kept(Mode mode, DuplicateItem item, params DuplicateItem[] staying) => string.Join(" ", DiskDeletion.KeptFor(item, staying, mode));

		foreach (Mode mode in Enum.GetValues<Mode>()) {
			Assert.Equal("b", Kept(mode, odd, a, b));
			Assert.Equal("b", Kept(mode, a, odd, b));
			Assert.Equal("a odd", Kept(mode, b, a, odd)); // the preferred one first
			Assert.Equal("", Kept(mode, odd));
		}
		// The user chose to delete it, although no copy of it stays. But a link would lead to another video.
		Assert.Equal("a", Kept(Mode.Trash, odd, a));
		Assert.Equal("a", Kept(Mode.Permanently, odd, a));
		Assert.Equal("", Kept(Mode.SymbolicLink, odd, a));
		Assert.Equal("", Kept(Mode.HardLink, odd, a));
	}

	// ── Dry run ─────────────────────────────────────────────────────────

	[Theory]
	[InlineData(Mode.Permanently)]
	[InlineData(Mode.Trash)]
	internal void ADryRun_ChecksButChangesNothing(Mode mode) {
		var disk = new FakeDisk("a", "b");

		Assert.Equal(["a Deleted", "gone Missing"], disk.Run(mode, ["a", "gone"], ["b"], dryRun: true));
		Assert.Equal(["a LastCopy"], disk.Run(mode, ["a"], ["offline"], dryRun: true));
		Assert.Empty(disk.Log);
		Assert.Equal(2, disk.Files.Count);
	}
}

/// <summary>
/// "Replace with links" on real files. The file used to be deleted first, so a link that could not be made
/// (no permission, another drive) left nothing.
/// </summary>
public sealed class ReplaceWithLinkTests : IDisposable {
	readonly string dir = Directory.CreateTempSubdirectory("vdf-links-").FullName;
	readonly string path, kept;

	public ReplaceWithLinkTests() {
		File.WriteAllText(path = Path.Combine(dir, "copy.mp4"), "the copy");
		File.WriteAllText(kept = Path.Combine(dir, "kept.mp4"), "the kept file");
	}

	public void Dispose() => Directory.Delete(dir, recursive: true);

	/// <summary>Both files as they were, and nothing else.</summary>
	void AssertUntouched() {
		Assert.Equal("the copy", File.ReadAllText(path));
		Assert.Null(new FileInfo(path).LinkTarget);
		Assert.Equal(2, Directory.GetFileSystemEntries(dir).Length);
	}

	[Fact]
	public void HardLink_TakesThePlaceOfTheFile() {
		ReplaceWithLink(path, kept, hardLink: true);

		Assert.True(HardLinkUtils.AreSameFile(path, kept));
		Assert.Equal("the kept file", File.ReadAllText(path));
		Assert.Equal(2, Directory.GetFileSystemEntries(dir).Length);

		// Again, with two names of one file: nothing to do, nothing left behind.
		ReplaceWithLink(path, kept, hardLink: true);
		Assert.True(HardLinkUtils.AreSameFile(path, kept));
		Assert.Equal(2, Directory.GetFileSystemEntries(dir).Length);
	}

	[Fact]
	public void SymbolicLink_TakesThePlaceOfTheFile_OrLeavesItWhenLinksAreNotAllowed() {
		bool allowed = true;
		try {
			// Windows wants administrator rights or its developer mode.
			File.CreateSymbolicLink(Path.Combine(dir, "try"), kept);
			File.Delete(Path.Combine(dir, "try"));
		}
		catch (IOException) { allowed = false; }

		if (!allowed) {
			Assert.Throws<IOException>(() => ReplaceWithLink(path, kept, hardLink: false));
			AssertUntouched();
			return;
		}
		ReplaceWithLink(path, kept, hardLink: false);
		Assert.Equal(kept, new FileInfo(path).LinkTarget);

		// A link to that link leads to the file itself, so it survives the one in the middle.
		string third = Path.Combine(dir, "third.mp4");
		File.WriteAllText(third, "another copy");
		ReplaceWithLink(third, path, hardLink: false);
		Assert.Equal(kept, new FileInfo(third).LinkTarget);
		Assert.Equal(3, Directory.GetFileSystemEntries(dir).Length);
	}

	[Theory]
	[InlineData(true)]
	[InlineData(false)]
	public void ALinkThatLeadsNowhere_LeavesTheFile(bool hardLink) {
		File.Delete(kept);

		Assert.ThrowsAny<IOException>(() => ReplaceWithLink(path, kept, hardLink));
		File.WriteAllText(kept, "");
		AssertUntouched();
	}

	[Fact]
	public void AFileInUse_StaysAndNoLinkIsLeftBehind() {
		if (!OperatingSystem.IsWindows()) return; // elsewhere an open file can be replaced
		using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
			Assert.ThrowsAny<Exception>(() => ReplaceWithLink(path, kept, hardLink: true));

		AssertUntouched();
	}
}
