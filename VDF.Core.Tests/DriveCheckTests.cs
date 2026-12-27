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
using static VDF.Core.Utils.DriveCheck;

namespace VDF.Core.Tests;

/// <summary>
/// "Clean database" removed the entries of every file it could not find, also when only the drive was not
/// connected. A deleted file and a missing drive have to be told apart.
/// </summary>
public class DriveCheckTests {
	/// <summary>Folders by path: true has something in it, false is empty, all others are missing.</summary>
	static bool IsMounted(string folder, string[] mounts, string[] fstab, params (string Path, bool Filled)[] folders) =>
		DriveCheck.IsMounted(folder, [.. mounts, "/"], fstab.ToHashSet(), path =>
			folders.FirstOrDefault(f => f.Path == path) is { Path: not null } found ? found.Filled ? Folder.Filled : Folder.Empty :
			folders.Any(f => f.Path.StartsWith(path.TrimEnd('/') + "/", StringComparison.Ordinal)) ? Folder.Filled : Folder.Missing);

	[Theory]
	[InlineData("/mnt/usb/films")]
	[InlineData("/media/usb/films")]
	[InlineData("/media/me/usb/films")]
	[InlineData("/run/media/me/usb/films")]
	[InlineData("/Volumes/usb/films")]
	[InlineData("/usb/films")] // a Docker container that was started without its volume
	public void AMissingOrEmptyFolderWhereDrivesAreMounted_IsNotConnected(string folder) {
		string usb = folder[..folder.LastIndexOf('/')], place = usb[..Math.Max(usb.LastIndexOf('/'), 0)];

		Assert.False(IsMounted(folder, [], [], ("/etc", true)));
		Assert.False(IsMounted(folder, [], [], ("/etc", true), (usb, false)));
		if (place != "")
			Assert.False(IsMounted(folder, ["/other"], [], (place + "/another", true)));

		Assert.True(IsMounted(folder, [usb], [], (usb, true)));
		Assert.False(IsMounted(folder, [usb], [], (usb, false))); // Docker made the host folder
	}

	[Fact]
	public void AFilledFolderThatIsNoMountPoint_IsAnOrdinaryFolder() {
		Assert.True(IsMounted("/mnt/usb/films", [], [], ("/mnt/usb", true)));
		Assert.True(IsMounted("/usb/films", [], [], ("/usb", true)));
		// Could be a drive of a user named "usb", so the entries stay.
		Assert.False(IsMounted("/media/usb/films", [], [], ("/media/usb", true)));
	}

	[Fact]
	public void ADeletedFolderOnTheSystemDrive_IsConnected() {
		Assert.True(IsMounted("/home/me/films", [], [], ("/home/me", true)));
		Assert.True(IsMounted("/home/me/films/old", [], [], ("/home/me/films", false)));
		Assert.True(IsMounted("/srv/films", [], [], ("/srv", true)));
	}

	[Fact]
	public void AFolderFromFstab_CountsAsADrive() {
		Assert.False(IsMounted("/srv/nas/films", [], ["/srv/nas"], ("/srv/nas", false)));
		Assert.False(IsMounted("/srv/nas/films", [], ["/srv/nas"], ("/srv/www", true)));
		Assert.True(IsMounted("/srv/nas/films", ["/srv/nas"], ["/srv/nas"], ("/srv/nas", true)));
		Assert.True(IsMounted("/srv/nasty/films", [], ["/srv/nas"], ("/srv/www", true)));
	}

	[Fact]
	public void FoldersOnADriveThatIsMountedAtTheUsualPlace_AreOrdinaryFolders() {
		Assert.True(IsMounted("/mnt/films/old", ["/mnt"], [], ("/mnt/music", true)));
		Assert.True(IsMounted("/media/me/films", ["/media"], [], ("/media/me", false)));
		// The longest mount point is the one that counts.
		Assert.False(IsMounted("/mnt/usb/films", ["/mnt", "/mnt/usb"], [], ("/mnt/usb", false)));
	}

	[Fact]
	public void Fstab_IsReadWithItsEscapes() {
		var places = ParseFstab([
			"# /etc/fstab", "", "UUID=1  /  ext4 defaults 0 1", "UUID=2\t/srv/my\\040films/\text4\tnofail 0 2",
			"//nas/video /srv/nas cifs credentials=/root/c 0 0", "UUID=3 none swap sw 0 0", "broken"
		]);

		Assert.Equal(["/", "/srv/my films", "/srv/nas"], places.Order());
	}

	[Fact]
	public void Look_TellsPresentDeletedAndOfflineApart() {
		string dir = Directory.CreateTempSubdirectory("vdf-drives-").FullName;
		try {
			string file = Path.Combine(dir, "a.mp4");
			File.WriteAllText(file, "a");
			string offline = OperatingSystem.IsWindows()
				? $@"{Enumerable.Range('A', 26).Select(c => (char)c).First(c => !Directory.Exists($@"{c}:\") && DriveInfo.GetDrives().All(d => d.Name[0] != c))}:\films\a.mp4"
				: "/mnt/vdf-no-such-drive/films/a.mp4";
			var drives = new DriveCheck();

			Assert.Equal(State.Present, drives.Look(file));
			Assert.Equal(State.Deleted, drives.Look(Path.Combine(dir, "gone.mp4")));
			Assert.Equal(State.Deleted, drives.Look(Path.Combine(dir, "gone", "too", "a.mp4")));
			Assert.Equal(State.Offline, drives.Look(offline));
			Assert.False(drives.IsConnected(offline));
			Assert.False(drives.IsConnected(""));
		}
		finally { Directory.Delete(dir, recursive: true); }
	}

	[Fact]
	public void AFolderLinkWithoutItsTarget_IsNotConnected() {
		string dir = Directory.CreateTempSubdirectory("vdf-drives-").FullName;
		string target = Path.Combine(dir, "drive"), link = Path.Combine(dir, "link");
		Directory.CreateDirectory(target);
		FolderLink.Create(link, target);
		try {
			Assert.Equal(State.Deleted, new DriveCheck().Look(Path.Combine(link, "a.mp4")));
			Directory.Move(target, target + " unplugged");
			Assert.Equal(State.Offline, new DriveCheck().Look(Path.Combine(link, "films", "a.mp4")));
		}
		finally {
			if (OperatingSystem.IsWindows())
				Directory.Delete(link);
			Directory.Delete(dir, recursive: true);
		}
	}
}
