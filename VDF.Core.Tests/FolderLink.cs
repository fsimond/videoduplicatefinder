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

using System.Diagnostics;

namespace VDF.Core.Tests;

/// <summary>Second ways to a folder, as tests can make them without special rights.</summary>
static class FolderLink {
	/// <summary>
	/// A junction on Windows, a symbolic link elsewhere. Windows wants it removed with <see cref="Remove"/>
	/// before the folder around it is deleted.
	/// </summary>
	public static void Create(string link, string target) {
		if (!OperatingSystem.IsWindows()) {
			Directory.CreateSymbolicLink(link, target);
			return;
		}
		var start = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") {
			CreateNoWindow = true,
			UseShellExecute = false,
			RedirectStandardOutput = true,
		};
		using (var process = Process.Start(start)!)
			process.WaitForExit();
		Assert.True(Directory.Exists(link), $"no junction could be made at '{link}'");
	}

	public static void Remove(string link) {
		if (OperatingSystem.IsWindows() && Directory.Exists(link))
			Directory.Delete(link, recursive: false);
	}

	/// <summary>
	/// The path over the network of a file on this PC, through the share Windows makes for every drive. Null
	/// when it cannot be used, which is the case without administrator rights in some setups.
	/// </summary>
	public static string? OverTheNetwork(string path) {
		if (!OperatingSystem.IsWindows() || path[1] != ':')
			return null;
		string share = $@"\\localhost\{path[0]}$\";
		return Directory.Exists(share) ? share + path[3..] : null;
	}
}
