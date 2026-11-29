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

using VDF.Core;
using VDF.Core.Utils;

namespace VDF.Core.Tests;

// A compare with "include non-existing files" keeps deleted/offline entries in the results.
// Looking those up by path used new FileEntry(path), which stats the file: the track-language
// backfill after the comparison threw FileNotFoundException and aborted the whole compare at
// 100%. The lookups must work from the path alone.
[Collection("DatabaseUtils")]
public class MissingFileLookupTests : IDisposable {
	readonly string missingPath = Path.Combine(Path.GetTempPath(), "vdf-missing-" + Guid.NewGuid().ToString("N"), "gone.mp4");
	readonly FileEntry entry;

	public MissingFileLookupTests() {
		entry = new FileEntry {
			_Path = missingPath,
			Folder = Path.GetDirectoryName(missingPath)!,
			FileSize = 1,
		};
		DatabaseUtils.Database.Add(entry);
	}

	public void Dispose() => DatabaseUtils.Database.Remove(entry);

	[Fact]
	public void FindByPath_ReturnsEntryOfMissingFile() {
		Assert.False(File.Exists(missingPath));
		Assert.Same(entry, DatabaseUtils.FindByPath(missingPath));
	}

	[Fact]
	public void FindByPath_UnknownPath_ReturnsNull() {
		Assert.Null(DatabaseUtils.FindByPath(missingPath + ".other"));
	}

	[Fact]
	public void BlacklistFileEntry_MissingFile_FlagsEntryWithoutThrowing() {
		ScanEngine.BlackListFileEntry(missingPath);
		Assert.True(entry.Flags.Has(EntryFlags.ManuallyExcluded));
	}

	[Fact]
	public void LookupKey_DoesNotTouchTheFileSystem() {
		FileEntry key = FileEntry.CreateLookupKey(missingPath);
		Assert.Equal(entry, key);
		Assert.Equal(entry.GetHashCode(), key.GetHashCode());
	}

	[Fact]
	public void CachedComparison_OnlyGroupsVideosWithTheSameSamplingMode() {
		var engine = new ScanEngine();
		engine.EnsureThumbnailPositions();
		var fast = CachedVideo("fast.mp4", VideoSamplingMode.FastDecode);
		var full = CachedVideo("full.mp4", VideoSamplingMode.FullDecode);
		var legacy = CachedVideo("legacy.mp4", VideoSamplingMode.Unversioned);
		var secondLegacy = CachedVideo("legacy-copy.mp4", VideoSamplingMode.Unversioned);
		FileEntry[] entries = [fast, full, legacy, secondLegacy];
		try {
			foreach (FileEntry video in entries)
				DatabaseUtils.Database.Add(video);
			engine.ScanForDuplicates();
			Assert.Equal(2, engine.Duplicates.Count);
			Assert.Contains(engine.Duplicates, d => d.Path == legacy.Path);
			Assert.Contains(engine.Duplicates, d => d.Path == secondLegacy.Path);
		}
		finally {
			foreach (FileEntry video in entries)
				DatabaseUtils.Database.Remove(video);
		}

		FileEntry CachedVideo(string name, VideoSamplingMode mode) {
			var video = new FileEntry {
				_Path = Path.Combine(entry.Folder, name), Folder = entry.Folder, FileSize = 1,
				mediaInfo = new MediaInfo { Duration = TimeSpan.FromSeconds(20) },
				invalid = false, SamplingMode = mode,
			};
			video.grayBytes[video.GetGrayBytesIndex(engine.positionList[0])] = Enumerable.Repeat((byte)128, 1024).ToArray();
			return video;
		}
	}
}
