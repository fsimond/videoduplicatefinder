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

using System.Reactive;
using ReactiveUI;
using VDF.Core;
using VDF.Core.Utils;
using VDF.GUI.Data;
using VDF.GUI.ViewModels;

namespace VDF.GUI.HeadlessTests;

/// <summary>
/// Scans on the real main window with a database folder of its own. The files are real, but only the database knows
/// their pictures.
/// </summary>
public abstract class PictureScans : IDisposable {
	protected readonly string dir = Directory.CreateTempSubdirectory("vdf-pictures-").FullName;

	public void Dispose() => Directory.Delete(dir, true);

	protected string PathOf(string name) => Path.Combine(dir, name + ".jpg");

	protected Task Run(Func<MainWindowVM, Task> body, bool rememberDeleted = false) => HeadlessUi.Run(async () => {
		var (_, vm) = HeadlessUi.Shell();
		var settings = SettingsFile.Instance;
		var before = (settings.CustomDatabaseFolder, settings.IncludeImages, settings.Percent, settings.GeneratePreviewThumbnails,
			settings.BackupAfterListChanged, settings.RememberDeletedContent, settings.AutoCheckDeletedContentMatches);
		try {
			(settings.CustomDatabaseFolder, settings.IncludeImages, settings.Percent, settings.GeneratePreviewThumbnails) = (dir, true, 95, false);
			(settings.BackupAfterListChanged, settings.RememberDeletedContent, settings.AutoCheckDeletedContentMatches) = (false, rememberDeleted, rememberDeleted);
			Assert.True(await ScanEngine.LoadDatabase(dir));
			DatabaseUtils.Database.Clear();
			vm.Duplicates.Clear();
			await body(vm);
		}
		finally {
			vm.Duplicates.Clear();
			vm.RebuildResultsList();
			(settings.CustomDatabaseFolder, settings.IncludeImages, settings.Percent, settings.GeneratePreviewThumbnails,
				settings.BackupAfterListChanged, settings.RememberDeletedContent, settings.AutoCheckDeletedContentMatches) = before;
			DatabaseUtils.CustomDatabaseFolder = null;
			DatabaseUtils.InvalidateDatabaseFolder();
			DatabaseUtils.Database.Clear();
			HeadlessUi.Pump();
		}
	});

	/// <summary>The same picture for all, brightened by some levels: up to 12 levels apart, two of them match.</summary>
	protected void Add(string name, int level, bool exists = true) {
		if (exists)
			File.WriteAllText(PathOf(name), name);
		var frame = new byte[GrayBytesUtils.GrayByteValueLength];
		new Random(1).NextBytes(frame);
		for (int i = 0; i < frame.Length; i++)
			frame[i] = (byte)(frame[i] / 2 + 32 + level);
		var entry = new FileEntry { Path = PathOf(name), FileSize = 1000 + DatabaseUtils.Database.Count, IsImage = true, invalid = false, mediaInfo = new MediaInfo() };
		entry.grayBytes[0] = frame;
		DatabaseUtils.Database.Add(entry);
	}

	/// <summary>What the button does after its questions. Needs no FFmpeg.</summary>
	protected static async Task<string> Compare(MainWindowVM vm) {
		vm.Duplicates.Clear();
		vm.IsReadyToCompare = false;
		vm.SyncCoreSettings();
		vm.Scanner.StartCompare();
		for (var end = DateTime.UtcNow.AddSeconds(20); !vm.IsReadyToCompare; await Task.Delay(5))
			Assert.True(DateTime.UtcNow < end, vm.Scanner.AbortReason ?? "The scan does not end.");
		return Names(vm.Duplicates);
	}

	protected static string Names(IEnumerable<DuplicateItemVM> files) => string.Join(' ', files.Select(d => Path.GetFileNameWithoutExtension(d.ItemInfo.Path)).Order());
	protected static string Checked(MainWindowVM vm) => Names(vm.Duplicates.Where(d => d.Checked));

	/// <summary>Runs one of the commands that keep a file of each group and check others. It prefers <paramref name="keep"/>.</summary>
	/// <param name="command">Its name in <see cref="MainWindowVM"/>.</param>
	protected static void KeepOne(MainWindowVM vm, string command, DuplicateItemVM keep) {
		vm.ClearCheckedItemsCommand.Execute().Subscribe();
		keep.Checked = true; // by another command before
		// Each command prefers this one for a reason of its own, some because it is the first.
		vm.Duplicates.Remove(keep);
		vm.Duplicates.Insert(0, keep);
		foreach (DuplicateItemVM file in vm.Duplicates) {
			bool isBetter = file == keep && command != nameof(MainWindowVM.CheckWhenIdenticalCommand);
			file.ItemInfo.DateCreated = file.ItemInfo.DateModified = new DateTime(2020, 1, !isBetter ? 10 : command == nameof(MainWindowVM.CheckOldestCommand) ? 20 : 1);
			file.ItemInfo.SizeLong = isBetter ? 1 : 100;
			file.ItemInfo.FrameSizeInt = isBetter ? 200 : 100;
		}
		vm.RebuildResultsList();

		switch (command) {
		case nameof(MainWindowVM.KeepBestInGroup):
			vm.KeepBestInGroup(keep.ItemInfo.GroupId);
			break;
		case nameof(MainWindowVM.RunCustomSelection):
			vm.RunCustomSelection(new CustomSelectionData { IgnoreGroupsWithCheckedItems = false });
			break;
		case nameof(MainWindowVM.KeepHighlightedAndAdvanceCommand):
			var selection = vm.NewResultsSelectionProvider;
			vm.NewResultsSelectionProvider = () => [keep];
			vm.KeepHighlightedAndAdvanceCommand.Execute().Subscribe();
			vm.NewResultsSelectionProvider = selection;
			break;
		default:
			((ReactiveCommand<Unit, Unit>)typeof(MainWindowVM).GetProperty(command)!.GetValue(vm)!).Execute().Subscribe();
			break;
		}
	}
}
