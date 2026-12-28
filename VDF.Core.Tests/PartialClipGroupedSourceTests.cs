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
// A video the visual duplicate scan already grouped (a full copy exists) must still be able
// to act as the source of a partial clip. The audio pass used to skip every grouped video,
// so adding a full copy of a source made its previously detected clip disappear.

using VDF.Core.Utils;
using VDF.Core.ViewModels;

namespace VDF.Core.Tests;

[Collection("DatabaseUtils")] // ScanForPartialDuplicates reads the shared static database
public class PartialClipGroupedSourceTests : IDisposable {

	readonly List<FileEntry> added = new();
	readonly string root = @"C:\vdf-grouped-" + Guid.NewGuid().ToString("N");

	public void Dispose() {
		foreach (var e in added)
			DatabaseUtils.Database.Remove(e);
	}

	FileEntry Add(string folder, string name, double durationSeconds, uint[] fingerprint) {
		var entry = new FileEntry {
			_Path = Path.Combine(root, folder, name),
			Folder = Path.Combine(root, folder),
			FileSize = 1,
			invalid = false,
			IsImage = false,
			AudioFingerprint = fingerprint,
			mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(durationSeconds) },
		};
		DatabaseUtils.Database.Add(entry);
		added.Add(entry);
		return entry;
	}

	static readonly uint[] SourceFingerprint =
		{ 0x0F0F0F0F, 0x12345678, 0xA5A5A5A5, 0xDEADBEEF, 0xCAFEBABE, 0x11223344, 0x55667788, 0x99AABBCC, 0x0BADF00D, 0xFEEDFACE,
		  0x13579BDF, 0x2468ACE0, 0x0F1E2D3C, 0x4B5A6978, 0x8796A5B4, 0xC3D2E1F0, 0x10203040, 0x50607080, 0x90A0B0C0, 0xD0E0F000,
		  0x01234567, 0x89ABCDEF, 0xFEDCBA98, 0x76543210, 0x0A0B0C0D, 0x1A1B1C1D, 0x2A2B2C2D, 0x3A3B3C3D, 0x4A4B4C4D, 0x5A5B5C5D };

	/// <summary>Seconds 12..20 of the 30-second source.</summary>
	static uint[] ClipFingerprint => SourceFingerprint[12..21];

	static ScanEngine NewEngine() {
		var engine = new ScanEngine();
		engine.Settings.EnablePartialClipDetection = true;
		engine.Settings.PartialClipRequireVisualMatch = false; // no frame decoding in this test
		engine.ElapsedTimer.Start();
		return engine;
	}

	/// <summary>What the visual duplicate scan leaves behind for a source and its full copy.</summary>
	static Guid GroupAsFullDuplicates(ScanEngine engine, params FileEntry[] members) {
		Guid group = Guid.NewGuid();
		foreach (FileEntry member in members)
			engine.Duplicates.Add(new DuplicateItem(member, 0f, group, DuplicateFlags.None));
		return group;
	}

	[Fact]
	public void ClipOfASourceWithoutCopies_IsFound() {
		var engine = NewEngine();
		var source = Add("a", "source.mp4", 30, SourceFingerprint);
		var clip = Add("a", "clip.mp4", 9, ClipFingerprint);

		engine.ScanForPartialDuplicates();

		var clipResult = Assert.Single(engine.Duplicates, d => d.Path == clip.Path);
		Assert.Equal(Assert.Single(engine.Duplicates, d => d.Path == source.Path).GroupId, clipResult.GroupId);
		Assert.Equal(TimeSpan.FromSeconds(12), clipResult.PartialClipOffset);
	}

	[Fact]
	public void AddingAFullCopyOfTheSource_KeepsTheClip_InTheExistingGroup() {
		var engine = NewEngine();
		var source = Add("a", "source.mp4", 30, SourceFingerprint);
		var copy = Add("b", "source-copy.mp4", 30, SourceFingerprint);
		var clip = Add("a", "clip.mp4", 9, ClipFingerprint);
		Guid group = GroupAsFullDuplicates(engine, source, copy);

		engine.ScanForPartialDuplicates();

		var clipResult = Assert.Single(engine.Duplicates, d => d.Path == clip.Path);
		Assert.True(clipResult.Flags.HasFlag(DuplicateFlags.PartialClip));
		Assert.Equal(TimeSpan.FromSeconds(12), clipResult.PartialClipOffset);
		Assert.Equal(group, clipResult.GroupId);
		// The grouped videos are not added a second time.
		Assert.Single(engine.Duplicates, d => d.Path == source.Path);
		Assert.Single(engine.Duplicates, d => d.Path == copy.Path);
		Assert.Equal(3, engine.Duplicates.Count);
	}

	/// <summary>A group can contain files that match only some of the others. Not all of them can take the place of the clip.</summary>
	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public void ClipOfAGroupWithDifferentFiles_MatchesTheOnesOfItsSource(bool sourceIsOutlier) {
		var engine = NewEngine();
		FileEntry source = Add("a", "source.mp4", 30, SourceFingerprint), clip = Add("a", "clip.mp4", 9, ClipFingerprint), secondClip = Add("a", "clip2.mp4", 8, ClipFingerprint[1..]);
		FileEntry[] others = new[] { "copy", "similar", "different" }.Select(name => Add("b", name + ".mp4", 20, [])).ToArray(); // without sound: no sources
		GroupAsFullDuplicates(engine, [source, .. others]);
		DuplicateItem Item(string name) => engine.Duplicates.Single(d => Path.GetFileNameWithoutExtension(d.Path) == name);
		foreach (var (name, i) in new[] { "source", "copy", "similar", "different" }.Select((name, i) => (name, i)))
			Item(name).NumberInGroup = i + 1;
		// The last one matches only the third one, which matches all.
		Item(sourceIsOutlier ? "source" : "different").MatchesOnly = sourceIsOutlier ? [2, 3] : [3];
		if (!sourceIsOutlier)
			Item("similar").MatchesOnly = [1, 2, 4];

		engine.ScanForPartialDuplicates();

		string[] Matching(string name) => engine.Duplicates.Where(d => d.Matches(Item(name))).Select(d => Path.GetFileNameWithoutExtension(d.Path)).Where(n => n != name).Order().ToArray();
		Assert.Equal(6, engine.Duplicates.Count);
		Assert.Equal(["copy", "similar", "source"], Matching("clip"));
		Assert.Equal(["copy", "similar", "source"], Matching("clip2")); // the clips can be from different parts
		Assert.Equal(sourceIsOutlier ? ["copy", "similar"] : ["similar"], Matching("different"));
		Assert.Equal(sourceIsOutlier ? "source 4" : "different 1", string.Join(", ", DuplicateItem.CountMatchesOfOutliers(engine.Duplicates).Select(o => $"{Path.GetFileNameWithoutExtension(o.Key.Path)} {o.Value}")));
		Assert.Equal([5, 6], new[] { "clip", "clip2" }.Select(name => Item(name).NumberInGroup).Order());
		Assert.All(new[] { "clip", "clip2" }, name => Assert.Equal([1, 2, 3], Item(name).MatchesOnly!));
	}

	/// <summary>
	/// The folder gate runs per pair: with "different folders only", the longest member may
	/// share the clip's folder while its copy does not. The clip must still be found.
	/// </summary>
	[Fact]
	public void FolderGate_UsesAnyGroupMemberThatPassesIt() {
		var engine = NewEngine();
		engine.Settings.FolderMatchMode = FolderMatchMode.DifferentFolderOnly;
		var source = Add("a", "source.mp4", 30, SourceFingerprint);
		var copy = Add("b", "source-copy.mp4", 30, SourceFingerprint);
		var clip = Add("a", "clip.mp4", 9, ClipFingerprint);
		Guid group = GroupAsFullDuplicates(engine, source, copy);

		engine.ScanForPartialDuplicates();

		var clipResult = Assert.Single(engine.Duplicates, d => d.Path == clip.Path);
		Assert.Equal(group, clipResult.GroupId);
		Assert.Equal(3, engine.Duplicates.Count);
	}

	/// <summary>
	/// The user marked a clip and its source as "not a match". The clip must not come up with the next source that
	/// it matches instead.
	/// </summary>
	[Fact]
	public void MarkedClip_IsNotShown_AlsoNotWithAnotherSource() {
		var other = Add("b", "longer.mp4", 40, [.. SourceFingerprint, .. SourceFingerprint[..10]]);
		var source = Add("a", "source.mp4", 30, SourceFingerprint);
		var clip = Add("a", "clip.mp4", 9, ClipFingerprint);
		string[] Found(params string[][] marks) {
			var engine = NewEngine();
			engine.NotAMatch = new NotAMatchMarks(marks.Select(m => m.ToHashSet(PathComparer.ForCurrentPlatform)).ToList());
			engine.ScanForPartialDuplicates();
			Assert.True(engine.Duplicates.Select(d => d.GroupId).Distinct().Count() <= 1);
			return engine.Duplicates.Select(d => Path.GetFileNameWithoutExtension(d.Path)).Order().ToArray();
		}

		Assert.Equal(["clip", "longer", "source"], Found());
		Assert.Equal(["longer", "source"], Found([other.Path, clip.Path]));
		Assert.Equal(["clip", "longer"], Found([other.Path, source.Path]));
		Assert.Equal(["clip", "longer", "source"], Found([source.Path, clip.Path])); // both are parts of the longer one
		Assert.Empty(Found([other.Path, clip.Path], [source.Path, other.Path])); // not a source without clips
	}

	/// <summary>Grouped videos act as sources only: two grouped copies of a clip stay where they are.</summary>
	[Fact]
	public void GroupedVideos_AreNotRegroupedAsClips() {
		var engine = NewEngine();
		var source = Add("a", "source.mp4", 30, SourceFingerprint);
		var clip = Add("a", "clip.mp4", 9, ClipFingerprint);
		var clipCopy = Add("b", "clip-copy.mp4", 9, ClipFingerprint);
		Guid clipGroup = GroupAsFullDuplicates(engine, clip, clipCopy);

		engine.ScanForPartialDuplicates();

		Assert.All(engine.Duplicates, d => Assert.Equal(clipGroup, d.GroupId));
		Assert.DoesNotContain(engine.Duplicates, d => d.Path == source.Path);
	}
}
