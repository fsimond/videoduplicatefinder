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
}
