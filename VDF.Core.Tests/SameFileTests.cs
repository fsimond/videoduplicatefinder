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
using static VDF.Core.Utils.HardLinkUtils;

namespace VDF.Core.Tests;

/// <summary>
/// One file that is reached through two paths was listed as a duplicate of itself, and deleting "the other
/// one" deleted the only copy.
/// </summary>
[Collection("DatabaseUtils")] // the pass over the results looks files up in the shared static database
public sealed class SameFileTests : IDisposable {
	readonly string root, videos, link;

	public SameFileTests() {
		root = Directory.CreateTempSubdirectory("vdf-samefile-").FullName;
		// The temp folder can have a short name (C:\Users\RUNNER~1) or be a link itself (macOS).
		if (!OperatingSystem.IsWindows())
			root = FileUtils.ResolveSymlinks(root);
		else if (TryGetIdentity(root, out var identity) && identity.FinalPath is { } real)
			root = real.Replace(@"\\?\", "");
		Directory.CreateDirectory(videos = Path.Combine(root, "videos"));
		FolderLink.Create(link = Path.Combine(root, "a"), videos);
	}

	public void Dispose() {
		FolderLink.Remove(link);
		Directory.Delete(root, recursive: true);
		DatabaseUtils.Database.Clear();
	}

	string NewFile(string name, string content = "video", string? folder = null) {
		string path = Path.Combine(folder ?? videos, name);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, content);
		return path;
	}

	static SameEntry Compare(string path, string otherPath) {
		Assert.True(TryGetIdentity(path, out var a), path);
		Assert.True(TryGetIdentity(otherPath, out var b), otherPath);
		Assert.Equal(CompareEntries(path, a, otherPath, b), CompareEntries(otherPath, b, path, a));
		return CompareEntries(path, a, otherPath, b);
	}

	// ── Two paths to a file ─────────────────────────────────────────────

	[Fact]
	public void APathThroughAFolderLink_IsTheSameEntry_ACopyIsNot() {
		string file = NewFile("a.mp4");

		Assert.Equal(SameEntry.Yes, Compare(file, Path.Combine(link, "a.mp4")));
		Assert.Equal(SameEntry.No, Compare(file, NewFile("b.mp4")));
		Assert.Equal(SameEntry.No, Compare(file, NewFile("a.mp4", folder: Path.Combine(root, "other"))));
	}

	[Fact]
	public void AHardLink_IsNotTheSameEntry_BecauseTheDataSurvives() {
		string file = NewFile("a.mp4");
		string sameName = Path.Combine(root, "backup", "a.mp4");
		Directory.CreateDirectory(Path.GetDirectoryName(sameName)!);
		CreateHardLink(sameName, file);

		Assert.True(AreSameFile(file, sameName));
		Assert.Equal(SameEntry.No, Compare(file, sameName));
		Assert.Equal(SameEntry.Yes, Compare(file, Path.Combine(link, "a.mp4"))); // still, with two names
		Assert.True(IsOtherCopy(file, sameName, mayWrite: true));
	}

	[Fact]
	public void ThePathOverTheNetwork_IsTheSameEntry() {
		string file = NewFile("a.mp4");
		if (FolderLink.OverTheNetwork(file) is not { } overNetwork) return; // no share to test with

		Assert.Equal(SameEntry.Yes, Compare(file, overNetwork));
		Assert.False(IsOtherCopy(file, overNetwork, mayWrite: true));
		Assert.False(IsOtherCopy(overNetwork, file, mayWrite: true));
		Assert.Equal(SameEntry.No, Compare(NewFile("b.mp4"), overNetwork));
	}

	[Theory]
	// One file number on two volumes: a replica, or one folder over two shares.
	[InlineData(1ul, 7ul, 2ul, 7ul, "a.mp4", "a.mp4", SameEntry.Unsure)]
	[InlineData(1ul, 7ul, 2ul, 7ul, "a.mp4", "b.mp4", SameEntry.No)]
	[InlineData(1ul, 7ul, 2ul, 8ul, "a.mp4", "a.mp4", SameEntry.No)]
	// A server that does not number its files.
	[InlineData(1ul, 0ul, 1ul, 0ul, "a.mp4", "a.mp4", SameEntry.Unsure)]
	[InlineData(1ul, 0ul, 1ul, 0ul, "a.mp4", "b.mp4", SameEntry.No)]
	[InlineData(1ul, 7ul, 1ul, 7ul, "a.mp4", "a.mp4", SameEntry.Yes)]
	internal void OverTheNetwork_TheFileNumberDecides(ulong volume, ulong index, ulong otherVolume, ulong otherIndex, string name, string otherName, SameEntry expected) {
		string path = Path.Join(@"\\nas\share", name), otherPath = Path.Join(@"\\10.0.0.2\video", otherName);
		var a = new FileIdentity(@"\\?\UNC" + path[1..], volume, index, 1, 5000, 1, 1);
		var b = new FileIdentity(@"\\?\UNC" + otherPath[1..], otherVolume, otherIndex, 1, 5000, 1, 1);

		Assert.Equal(expected, CompareEntries(path, a, otherPath, b));
		Assert.Equal(SameEntry.No, CompareEntries(path, a, otherPath, b with { Size = 5001 }));
		if (expected == SameEntry.Yes)
			// A server that gives every file the same number.
			Assert.Equal(SameEntry.No, CompareEntries(path, a, otherPath, b with { Modified = 2 }));
	}

	// ── Is another copy left? ───────────────────────────────────────────

	[Fact]
	public void IsOtherCopy_OnlyForAFileThatStaysWhenTheFirstIsGone() {
		string file = NewFile("a.mp4");
		string copy = NewFile("copy.mp4");

		Assert.True(IsOtherCopy(file, copy, mayWrite: true));
		Assert.False(IsOtherCopy(file, file, mayWrite: true));
		Assert.False(IsOtherCopy(file, Path.Combine(link, "a.mp4"), mayWrite: true));
		Assert.False(IsOtherCopy(Path.Combine(link, "a.mp4"), file, mayWrite: true));
		Assert.False(IsOtherCopy(file, Path.Combine(videos, "missing.mp4"), mayWrite: true));
	}

	[Fact]
	public void IsOtherCopy_ForAFileThatIsALink() {
		string file = NewFile("a.mp4");
		string fileLink = Path.Combine(root, "link.mp4");
		try { File.CreateSymbolicLink(fileLink, file); }
		catch (IOException) { return; } // Windows without the right to make links

		Assert.True(IsOtherCopy(fileLink, file, mayWrite: true)); // only the link goes
		Assert.False(IsOtherCopy(file, fileLink, mayWrite: true)); // the link would lead nowhere
		File.Delete(file);
		Assert.False(IsOtherCopy(NewFile("b.mp4"), fileLink, mayWrite: true));
	}

	[Fact]
	public void IsSameFolder_TriesItOut_AndLeavesNothingBehind() {
		string other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;

		Assert.True(IsSameFolder(videos, link));
		Assert.True(IsSameFolder(link, videos));
		Assert.False(IsSameFolder(videos, other));
		Assert.True(IsSameFolder(Path.Combine(root, "missing"), other)); // cannot tell, so the file stays
		Assert.Empty(Directory.GetFileSystemEntries(videos));
		Assert.Empty(Directory.GetFileSystemEntries(other));
	}

	// ── The results of a scan ───────────────────────────────────────────

	static DuplicateItem Add(ScanEngine engine, Guid group, string path) {
		var item = new DuplicateItem { Path = path, GroupId = group, Folder = Path.GetDirectoryName(path)! };
		engine.Duplicates.Add(item);
		return item;
	}

	[Fact]
	public void Results_KeepOnePathPerFile_TheOneWithoutTheLink() {
		string file = NewFile("a.mp4"), copy = NewFile("copy.mp4");
		var engine = new ScanEngine();
		Guid group = Guid.NewGuid();
		Add(engine, group, Path.Combine(link, "a.mp4")); // the shorter path, but not the real one
		var direct = Add(engine, group, file);
		var other = Add(engine, group, copy);

		engine.DropSecondPathsToOneFile();

		Assert.Equal(new[] { direct, other }.ToHashSet(), engine.Duplicates.ToHashSet());
	}

	[Fact]
	public void Results_DropAGroupThatIsOneFile() {
		string file = NewFile("a.mp4"), first = NewFile("b.mp4"), second = NewFile("c.mp4");
		var engine = new ScanEngine();
		Guid alone = Guid.NewGuid(), real = Guid.NewGuid();
		Add(engine, alone, file);
		Add(engine, alone, Path.Combine(link, "a.mp4"));
		Add(engine, real, first);
		Add(engine, real, second);

		engine.DropSecondPathsToOneFile();

		Assert.Equal([first, second], engine.Duplicates.Select(d => d.Path).Order());
	}

	[Fact]
	public void Results_KeepHardLinks_CopiesWithTheSameName_AndFilesThatAreGone() {
		string file = NewFile("a.mp4");
		string hardLink = Path.Combine(root, "hard", "a.mp4"), copy = NewFile("a.mp4", folder: Path.Combine(root, "copy"));
		Directory.CreateDirectory(Path.GetDirectoryName(hardLink)!);
		CreateHardLink(hardLink, file);
		var engine = new ScanEngine();
		Guid group = Guid.NewGuid(), gone = Guid.NewGuid();
		foreach (string path in new[] { file, hardLink, copy })
			Add(engine, group, path);
		Add(engine, gone, Path.Combine(root, "x", "gone.mp4"));
		Add(engine, gone, Path.Combine(root, "y", "gone.mp4"));

		engine.DropSecondPathsToOneFile();

		Assert.Equal(5, engine.Duplicates.Count);
	}

	[Fact]
	public void Results_PreferTheDriveLetterOverTheNetworkPath() {
		string file = NewFile("a.mp4");
		if (FolderLink.OverTheNetwork(file) is not { } overNetwork) return; // no share to test with
		var engine = new ScanEngine();
		Guid group = Guid.NewGuid();
		Add(engine, group, overNetwork);
		var direct = Add(engine, group, file);
		var copy = Add(engine, group, NewFile("b.mp4"));

		engine.DropSecondPathsToOneFile();

		Assert.Equal(new[] { direct, copy }.ToHashSet(), engine.Duplicates.ToHashSet());
	}

	[Fact]
	public void Results_AFileLinkWithAnotherName_IsRecognizedByItsFlag() {
		string file = NewFile("a.mp4");
		string fileLink = Path.Combine(root, "z.mp4");
		try { File.CreateSymbolicLink(fileLink, file); }
		catch (IOException) { return; } // Windows without the right to make links
		var entry = new FileEntry(fileLink);
		Assert.True(entry.Flags.Has(EntryFlags.ReparsePoint));
		DatabaseUtils.Database.Add(entry);
		var engine = new ScanEngine();
		Guid group = Guid.NewGuid();
		Add(engine, group, fileLink);
		Add(engine, group, file);

		engine.DropSecondPathsToOneFile();

		Assert.Empty(engine.Duplicates);
	}
}
