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

using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.VisualTree;
using VDF.Core;
using VDF.Core.ViewModels;
using VDF.GUI.Utils;
using VDF.GUI.ViewModels;
using VDF.GUI.Views;

namespace VDF.GUI.HeadlessTests;

/// <summary>
/// A file that cannot be read at every sampled moment: the results say so, never call it the best while
/// there is a complete one, and leave the place of the missing frame empty.
/// </summary>
public class IncompleteFileTests {
	const string Incomplete = "Incomplete files do not count while the group has a complete one.";

	static DuplicateItemVM Video(string name, int width, Guid group = default, DuplicateFlags flags = DuplicateFlags.None) => new(new DuplicateItem {
		Path = $@"Z:\does\not\exist\{name}", GroupId = group, Flags = flags, Similarity = 98f, Duration = TimeSpan.FromSeconds(40),
		FrameSize = $"{width}x{width * 9 / 16}", FrameSizeInt = width * (width * 9 / 16),
		ThumbnailTimestamps = [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30)],
	});

	[Fact]
	public Task Best_IsACompleteFile() => HeadlessUi.Run(() => {
		var damaged = Video("damaged.mp4", 1920, flags: DuplicateFlags.Incomplete);
		DuplicateItemVM good = Video("good.mp4", 1280), small = Video("small.mp4", 640);
		string byResolution = MainWindowVM.PickBest([good, small], MainWindowVM.QualityCriteriaMap.Values).Tooltip;

		Assert.Equal((good, byResolution + " " + Incomplete), MainWindowVM.PickBest([damaged, small, good], MainWindowVM.QualityCriteriaMap.Values));
		// Resolution had no say in this one.
		Assert.Equal((small, Incomplete), MainWindowVM.PickBest([damaged, small], MainWindowVM.QualityCriteriaMap.Values));

		var damagedToo = Video("damaged-too.mp4", 640, flags: DuplicateFlags.Incomplete);
		Assert.Equal((damaged, byResolution), MainWindowVM.PickBest([damagedToo, damaged], MainWindowVM.QualityCriteriaMap.Values));
	});

	[Fact]
	public Task ResultsList_MarksTheFile() => HeadlessUi.Run(() => {
		var vm = ResultsFixture.CreatePopulatedViewModel();
		vm.Duplicates[0].ItemInfo.Flags = DuplicateFlags.Incomplete; // the one with the best values of its group
		vm.RebuildResultsList();
		var window = HeadlessUi.Show(new DuplicateResultsView { DataContext = vm });
		try {
			var marked = window.GetVisualDescendants().OfType<TextBlock>()
				.Where(t => t.Text == "Incomplete" && t.IsEffectivelyVisible)
				.Select(t => ((ResultsItemRow)t.DataContext!).Item);

			Assert.Equal([vm.Duplicates[0]], marked);
			Assert.Equal([vm.Duplicates[1], vm.Duplicates[2]], vm.ResultsRows.OfType<ResultsItemRow>().Where(r => r.IsBest).Select(r => r.Item));
			Assert.Contains(", Incomplete", vm.ResultsRows.OfType<ResultsItemRow>().First(r => r.Item == vm.Duplicates[0]).AccessibleName);
		}
		finally {
			window.Close();
		}
	});

	static byte[] Picture(int width, int height, uint color) {
		using var bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
		using (var fb = bitmap.Lock())
			for (int y = 0; y < height; y++)
				for (int x = 0; x < width; x++)
					Marshal.WriteInt32(fb.Address, y * fb.RowBytes + x * 4, (int)color);
		return bitmap.ToByteArray();
	}

	static Color PixelAt(Bitmap bitmap, int x, int y) {
		IntPtr buffer = Marshal.AllocHGlobal(4);
		try {
			bitmap.CopyPixels(new PixelRect(x, y, 1, 1), buffer, 4, 4);
			uint pixel = (uint)Marshal.ReadInt32(buffer);
			return bitmap.Format == PixelFormat.Rgba8888
				? Color.FromRgb((byte)pixel, (byte)(pixel >> 8), (byte)(pixel >> 16))
				: Color.FromUInt32(pixel | 0xFF000000);
		}
		finally {
			Marshal.FreeHGlobal(buffer);
		}
	}

	/// <summary>With a few levels of room for JPEG.</summary>
	static void AssertColor(uint expected, Color actual) {
		Color color = Color.FromUInt32(expected);
		Assert.True(Math.Abs(color.R - actual.R) + Math.Abs(color.G - actual.G) + Math.Abs(color.B - actual.B) < 30, $"expected {color}, got {actual}");
	}

	const uint Red = 0xFFC02020, Blue = 0xFF2020C0, Gray = 0xFF2B2B2B, LightGray = 0xFF6E6E6E;

	[Fact]
	public Task Thumbnail_ShowsACrossWhereAFrameIsMissing() => HeadlessUi.Run(() => {
		using Bitmap thumbnail = ImageUtils.JoinImages([Picture(160, 90, Red), [], Picture(160, 90, Blue), []], null, gridColumns: 2)!;

		Assert.Equal(new PixelSize(320, 180), thumbnail.PixelSize);
		AssertColor(Red, PixelAt(thumbnail, 80, 45));
		AssertColor(Blue, PixelAt(thumbnail, 80, 135));
		foreach (int top in new[] { 0, 90 }) {
			AssertColor(LightGray, PixelAt(thumbnail, 240, top + 45)); // where the two lines cross
			AssertColor(Gray, PixelAt(thumbnail, 240, top + 10));
			AssertColor(Gray, PixelAt(thumbnail, 180, top + 45));
		}
	});

	sealed class PartlyReadableVideo(DuplicateItemVM item, params int[] readable) : LargeThumbnailDuplicateItem(item) {
		protected override Bitmap? ReadFrame(TimeSpan position) =>
			readable.Contains((int)position.TotalSeconds) ? new Bitmap(new MemoryStream(Picture(320, 240, Red))) : null;
	}

	/// <summary>Both sides of the compare window show the same moment, also behind one that is missing on one side.</summary>
	[Fact]
	public Task CompareWindow_KeepsTheFramesInStep() => HeadlessUi.Run(() => {
		var damaged = new PartlyReadableVideo(Video("damaged.mp4", 640, flags: DuplicateFlags.Incomplete), 10, 30);
		damaged.LoadThumbnail();

		Assert.Equal(3, damaged.Frames.Count);
		AssertColor(Red, PixelAt(damaged.Frames[0], 100, 100));
		Assert.Equal(new PixelSize(640, 360), damaged.Frames[1].PixelSize); // in the proportions of the video
		AssertColor(LightGray, PixelAt(damaged.Frames[1], 320, 180));
		AssertColor(Gray, PixelAt(damaged.Frames[1], 320, 20));
		AssertColor(Red, PixelAt(damaged.Frames[2], 100, 100));
		Assert.NotNull(damaged.Thumbnail);

		var unreadable = new PartlyReadableVideo(Video("unreadable.mp4", 640));
		unreadable.LoadThumbnail();
		Assert.Empty(unreadable.Frames);
		Assert.Null(unreadable.Thumbnail);
	});

	/// <summary>The stored thumbnail of a damaged file is not shown for the complete one that takes its place.</summary>
	[Fact]
	public Task StoredThumbnail_IsAnotherOneOnceTheFileIsComplete() => HeadlessUi.Run(() => {
		string folder = Directory.CreateTempSubdirectory("vdf-incomplete").FullName;
		ThumbPack? before = ThumbCacheHelpers.Provider;
		ThumbCacheHelpers.Provider = ThumbPack.Open(folder);
		try {
			var item = Video("video.mp4", 640);
			var moments = item.ItemInfo.ThumbnailTimestamps.ToList();
			string? KeyOf(params byte[][] frames) {
				item.ItemInfo.SetThumbnails(frames.ToList(), moments);
				return item.ThumbnailKey;
			}
			byte[] red = Picture(160, 90, Red), blue = Picture(160, 90, Blue);

			string? damaged = KeyOf(red, [], blue), complete = KeyOf(red, blue, blue);

			Assert.NotEqual(damaged, complete);
			Assert.Equal(damaged, KeyOf(red, [], blue));
		}
		finally {
			ThumbCacheHelpers.Provider.Dispose();
			ThumbCacheHelpers.Provider = before;
			Directory.Delete(folder, true);
		}
	});
}
