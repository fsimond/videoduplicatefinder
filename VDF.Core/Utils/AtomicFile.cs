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

namespace VDF.Core.Utils {
	/// <summary>
	/// Replaces a file in one step: the new content is written next to it, and gets its name once it is on the disk.
	/// A crash or a power cut leaves the old content or the new one, never a part of it.
	/// </summary>
	static class AtomicFile {
		internal static void Write(string path, ReadOnlySpan<byte> content) {
			// A link stays a link: people keep their settings in a folder that is synchronized.
			path = new FileInfo(path) is { LinkTarget: not null } link ? link.ResolveLinkTarget(returnFinalTarget: true)!.FullName : path;
			string temp = path + ".tmp";
			try {
				using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None)) {
					if (!OperatingSystem.IsWindows() && File.Exists(path))
						CopyMode(path, stream);
					stream.Write(content);
					stream.Flush(flushToDisk: true);
				}
				File.Move(temp, path, overwrite: true);
			}
			// The folder is write-protected, another program has the file open, it is mounted into a container, or the
			// disk has no room for a second one.
			catch (Exception e) when (e is IOException or UnauthorizedAccessException && File.Exists(path)) {
				WriteInto(path, content);
			}
			finally {
				try { File.Delete(temp); } catch (Exception) { }
			}
		}

		/// <summary>Uses the space that the file already has. If it has to grow on a full disk, the old content stays.</summary>
		static void WriteInto(string path, ReadOnlySpan<byte> content) {
			using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read, bufferSize: 0);
			int length = (int)Math.Min(stream.Length, content.Length);
			stream.Position = length;
			try {
				stream.Write(content[length..]);
			}
			catch (IOException) {
				stream.SetLength(length);
				throw;
			}
			stream.Position = 0;
			stream.Write(content[..length]);
			stream.SetLength(content.Length);
		}

		[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
		static void CopyMode(string path, FileStream stream) {
			try { File.SetUnixFileMode(stream.SafeFileHandle, File.GetUnixFileMode(path)); }
			catch (Exception) { } // some file systems have none
		}

		/// <summary>The disk, or the space this user may take on it, is full.</summary>
		internal static bool IsDiskFull(Exception e) => e is IOException && (OperatingSystem.IsWindows()
			? (e.HResult & 0xFFFF) is 112 or 39 or 1295 // ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL, ERROR_DISK_QUOTA_EXCEEDED
			: e.HResult is 28 or 122 or 69); // ENOSPC, and EDQUOT on Linux and macOS
	}
}
