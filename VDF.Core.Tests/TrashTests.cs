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
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Text;
using VDF.Core.Utils;

namespace VDF.Core.Tests;

/// <summary>
/// The Windows recycle bin with real files. "Move to trash" used to delete files for good without a word when
/// the drive has no bin, the path is too long or the file is too large, together with all others of the batch.
/// The tests take their own files out of the bin again.
/// </summary>
public sealed class TrashTests : IDisposable {
	readonly string dir = Directory.CreateTempSubdirectory("vdf-trash-").FullName;

	public void Dispose() {
		if (OperatingSystem.IsWindows())
			TakeOutOfTheBin();
		Directory.Delete(dir, recursive: true);
	}

	string NewFile(string name) {
		string path = Path.Combine(dir, name);
		File.WriteAllText(path, name);
		return path;
	}

	/// <summary>
	/// Removes what came from this test's folder and returns the original names. Every file in the bin is a pair:
	/// $R… with the content and $I… with the original path, which starts at byte 28.
	/// </summary>
	[SupportedOSPlatform("windows")]
	string[] TakeOutOfTheBin() {
		string bin = Path.Combine(Path.GetPathRoot(dir)!, "$Recycle.Bin", WindowsIdentity.GetCurrent().User!.Value);
		var names = new List<string>();
		if (!Directory.Exists(bin))
			return [];
		foreach (string info in Directory.GetFiles(bin, "$I*")) {
			byte[] data;
			try { data = File.ReadAllBytes(info); }
			catch (IOException) { continue; } // another program is emptying the bin
			if (data.Length < 28 || !Encoding.Unicode.GetString(data, 28, data.Length - 28).TrimEnd('\0').StartsWith(dir + @"\", StringComparison.OrdinalIgnoreCase))
				continue;
			string content = Path.Combine(bin, "$R" + Path.GetFileName(info)[2..]);
			names.Add(File.ReadAllText(content));
			File.Delete(content);
			File.Delete(info);
		}
		return names.Order().ToArray();
	}

	[Fact]
	public void Windows_FilesEndUpInTheRecycleBin() {
		if (!OperatingSystem.IsWindows()) return;
		string a = NewFile("a.mp4"), b = NewFile("b.mp4");

		var results = Trash.Move([a, b, Path.Combine(dir, "missing.mp4")]);

		Assert.Equal([new(Trash.Status.Moved), new(Trash.Status.Moved)], results.Take(2));
		Assert.Equal(Trash.Status.Failed, results[2].Status);
		Assert.NotNull(results[2].Message);
		Assert.Empty(Directory.GetFiles(dir));
		Assert.Equal(["a.mp4", "b.mp4"], TakeOutOfTheBin());
	}

	[Fact]
	public void Windows_AFileInUse_FailsAlone() {
		if (!OperatingSystem.IsWindows()) return;
		string a = NewFile("a.mp4"), b = NewFile("b.mp4");

		IReadOnlyList<Trash.Result> results;
		using (new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.Read))
			results = Trash.Move([a, b]);

		Assert.Equal([Trash.Status.Failed, Trash.Status.Moved], results.Select(r => r.Status));
		Assert.True(File.Exists(a));
		Assert.Equal(["b.mp4"], TakeOutOfTheBin());
	}

	[Fact]
	public void Windows_NetworkFilesStay_AndDoNotTakeTheOthersWithThem() {
		if (!OperatingSystem.IsWindows()) return;
		string local = NewFile("local.mp4"), a = NewFile("a.mp4"), b = NewFile("b.mp4");
		if (FolderLink.OverTheNetwork(a) is not { } overNetwork) return; // no share to test with

		var results = Trash.Move([overNetwork, local, FolderLink.OverTheNetwork(b)!]);

		Assert.Equal([Trash.Status.NoTrash, Trash.Status.Moved, Trash.Status.NoTrash], results.Select(r => r.Status));
		Assert.Equal([a, b], Directory.GetFiles(dir).Order());
		Assert.Equal(["local.mp4"], TakeOutOfTheBin());
	}

	[Fact]
	public void Windows_AFileWithATooLongPath_StaysWithoutHoldingUpTheOthers() {
		if (!OperatingSystem.IsWindows()) return;
		Directory.CreateDirectory(Path.Combine(dir, new string('x', 200)));
		string tooLong = NewFile(Path.Combine(new string('x', 200), new string('y', 100) + ".mp4")), other = NewFile("other.mp4");

		var results = Trash.Move([tooLong, other]);

		Assert.Equal([Trash.Status.NoTrash, Trash.Status.Moved], results.Select(r => r.Status));
		Assert.True(File.Exists(tooLong));
		Assert.Equal(["other.mp4"], TakeOutOfTheBin());
	}

	[Fact]
	public void Windows_AFileThatIsTooLargeForTheBin_Stays() {
		if (!OperatingSystem.IsWindows()) return;
		string huge = NewFile("huge.mp4"), other = NewFile("other.mp4");
		// Sparse, so it takes no space: more terabytes than any bin holds by default.
		using (var fsutil = Process.Start(new ProcessStartInfo("fsutil", $"sparse setflag \"{huge}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!) {
			fsutil.WaitForExit();
			if (fsutil.ExitCode != 0) return; // not an NTFS drive
		}
		using (var file = new FileStream(huge, FileMode.Open, FileAccess.Write))
			file.SetLength(6L << 40);

		var results = Trash.Move([huge, other]);

		Assert.Equal([Trash.Status.NoTrash, Trash.Status.Moved], results.Select(r => r.Status));
		Assert.True(File.Exists(huge));
		Assert.Equal(["other.mp4"], TakeOutOfTheBin());
	}
}
