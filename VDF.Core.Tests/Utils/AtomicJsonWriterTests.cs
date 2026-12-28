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
using System.Text.Json.Serialization;
using VDF.Core.Utils;

namespace VDF.Core.Tests.Utils;

sealed record AtomicWriterPayload(string Name, int Count);

sealed class AtomicWriterRecursive {
	public AtomicWriterRecursive? Self { get; set; }
}

[JsonSerializable(typeof(AtomicWriterPayload))]
[JsonSerializable(typeof(AtomicWriterRecursive))]
partial class AtomicWriterTestJsonContext : JsonSerializerContext { }

public class AtomicJsonWriterTests : IDisposable {
	readonly string _dir;

	public AtomicJsonWriterTests() {
		_dir = Path.Combine(Path.GetTempPath(), "VDF.AtomicJsonWriter." + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(_dir);
	}

	public void Dispose() {
		try { Directory.Delete(_dir, recursive: true); } catch { /* ignore */ }
	}

	[Fact]
	public async Task RoundTrip_WritesValidJson() {
		string path = Path.Combine(_dir, "data.json");
		var value = new AtomicWriterPayload("hello", 42);

		await AtomicJsonWriter.WriteAsync(path, value, AtomicWriterTestJsonContext.Default.AtomicWriterPayload);

		Assert.True(File.Exists(path));
		var read = JsonSerializer.Deserialize<AtomicWriterPayload>(await File.ReadAllTextAsync(path));
		Assert.Equal(value, read);
	}

	[Fact]
	public async Task LeavesNoTempFile_OnSuccess() {
		string path = Path.Combine(_dir, "data.json");
		await AtomicJsonWriter.WriteAsync(path, new AtomicWriterPayload("ok", 1), AtomicWriterTestJsonContext.Default.AtomicWriterPayload);
		Assert.False(File.Exists(path + ".tmp"));
	}

	[Fact]
	public async Task OverwritesExistingFile() {
		string path = Path.Combine(_dir, "data.json");
		await File.WriteAllTextAsync(path, "stale contents that should be replaced");

		await AtomicJsonWriter.WriteAsync(path, new AtomicWriterPayload("new", 7), AtomicWriterTestJsonContext.Default.AtomicWriterPayload);

		var read = JsonSerializer.Deserialize<AtomicWriterPayload>(await File.ReadAllTextAsync(path));
		Assert.Equal(new AtomicWriterPayload("new", 7), read);
	}

	[Fact]
	public async Task FailedSerialize_LeavesOriginalUntouched_AndCleansTemp() {
		string path = Path.Combine(_dir, "data.json");
		await File.WriteAllTextAsync(path, "{\"name\":\"original\",\"count\":1}");

		// JsonSerializer cannot serialize an unbounded recursion: build one.
		var bad = new AtomicWriterRecursive();
		bad.Self = bad;

		await Assert.ThrowsAnyAsync<Exception>(async () =>
			await AtomicJsonWriter.WriteAsync(path, bad, AtomicWriterTestJsonContext.Default.AtomicWriterRecursive));

		Assert.True(File.Exists(path));
		Assert.Contains("original", await File.ReadAllTextAsync(path));
		Assert.False(File.Exists(path + ".tmp"));
	}

	const string Old = "{\"Name\":\"old\",\"Count\":1}", New = "{\"Name\":\"new\",\"Count\":2}";

	string OldFile() {
		string path = Path.Combine(_dir, "data.json");
		File.WriteAllText(path, Old);
		return path;
	}

	static void WriteNew(string path) => AtomicJsonWriter.Write(path, new AtomicWriterPayload("new", 2), AtomicWriterTestJsonContext.Default.AtomicWriterPayload);

	// Written into the file itself, it was empty for a moment, and a crash left it like that.
	[Fact]
	public void Write_ReplacesTheFile_InsteadOfWritingIntoIt() {
		string path = OldFile(), before = Path.Combine(_dir, "before.json");
		HardLinkUtils.CreateHardLink(before, path); // a second name for the old file

		WriteNew(path);

		Assert.Equal(New, File.ReadAllText(path));
		Assert.Equal(Old, File.ReadAllText(before));
		Assert.Equal(2, Directory.GetFiles(_dir).Length);
	}

	[Fact]
	public void Write_CreatesTheFile() {
		string path = Path.Combine(_dir, "data.json");
		WriteNew(path);
		Assert.Equal(New, File.ReadAllText(path));
	}

	// Some editors and backup programs do not let others replace a file that they have open.
	[Theory]
	[InlineData("{}")]
	[InlineData("{\"Name\":\"A longer text than the new one\",\"Count\":1}")]
	public void Write_WhenTheFileCannotBeReplaced_WritesIntoIt(string old) {
		if (!OperatingSystem.IsWindows()) return; // elsewhere an open file can be replaced
		string path = OldFile();
		File.WriteAllText(path, old);
		using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
			WriteNew(path);

		Assert.Equal(New, File.ReadAllText(path));
		Assert.Equal([path], Directory.GetFiles(_dir));
	}

	[Fact]
	public void Write_OnAFullDisk_UsesTheSpaceOfTheOldFile() {
		if (!OperatingSystem.IsLinux()) return; // /dev/full accepts no byte, like a full disk
		string path = OldFile();
		File.CreateSymbolicLink(path + ".tmp", "/dev/full");

		WriteNew(path);

		Assert.Equal(New, File.ReadAllText(path));
		Assert.Equal([path], Directory.GetFiles(_dir));

		File.Delete(path);
		File.CreateSymbolicLink(path + ".tmp", "/dev/full");
		Assert.True(AtomicFile.IsDiskFull(Assert.ThrowsAny<IOException>(() => WriteNew(path))));
		Assert.Empty(Directory.GetFiles(_dir)); // no empty file that cannot be read
	}

	[Fact]
	public void Write_ThatFails_LeavesTheOldFile() {
		if (!OperatingSystem.IsWindows()) return; // elsewhere an open file can be replaced
		string path = OldFile();
		using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
			Assert.ThrowsAny<IOException>(() => WriteNew(path));

		Assert.Equal(Old, File.ReadAllText(path));
		Assert.Equal([path], Directory.GetFiles(_dir));
	}

	[Fact]
	public void Write_KeepsALink() {
		string target = OldFile(), link = Path.Combine(_dir, "link.json");
		try { File.CreateSymbolicLink(link, target); }
		catch (Exception) { return; } // needs a right that not every Windows account has

		WriteNew(link);

		Assert.Equal(target, new FileInfo(link).LinkTarget);
		Assert.Equal(New, File.ReadAllText(target));
		Assert.Equal(2, Directory.GetFiles(_dir).Length);
	}

	[Fact]
	public void Write_KeepsWhoMayReadTheFile() {
		if (OperatingSystem.IsWindows()) return; // POSIX
		string path = OldFile();
		File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);

		WriteNew(path);

		Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
	}

	[Fact]
	public void IsDiskFull_KnowsTheErrorOfWindows() {
		if (!OperatingSystem.IsWindows()) return; // see DatabaseRecoveryTests for Linux
		// Windows refuses to reserve more than is free, and writes nothing.
		var tooMuch = new FileStreamOptions {
			Mode = FileMode.CreateNew, Access = FileAccess.Write,
			PreallocationSize = new DriveInfo(_dir).AvailableFreeSpace + (1L << 40)
		};
		Assert.True(AtomicFile.IsDiskFull(Assert.ThrowsAny<IOException>(() => new FileStream(Path.Combine(_dir, "big"), tooMuch))));
		Assert.False(AtomicFile.IsDiskFull(new FileNotFoundException()));
		Assert.False(AtomicFile.IsDiskFull(new UnauthorizedAccessException()));
	}
}
