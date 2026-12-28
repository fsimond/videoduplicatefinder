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

namespace VDF.Core.Tests.Utils;

public class FrameDifferenceTests {
	const int Pixels = GrayBytesUtils.GrayByteValueLength;

	/// <summary>A picture of one brightness, except for the first pixels.</summary>
	static byte[] Picture(byte brightness, int first = 0, byte firstBrightness = 0) {
		var picture = new byte[Pixels];
		Array.Fill(picture, brightness);
		Array.Fill(picture, firstBrightness, 0, first);
		return picture;
	}

	static byte[] Noise(Random random, int length = Pixels) {
		var picture = new byte[length];
		random.NextBytes(picture);
		return picture;
	}

	static FrameDifference Compare(byte[] a, byte[] b, bool ignoreBlack = true, bool ignoreWhite = true) {
		FrameDifference result = default;
		result.Add(a, b, ignoreBlack, ignoreWhite);
		return result;
	}

	[Fact]
	public void EqualPictures_DoNotDiffer() {
		byte[] picture = Noise(new Random(42));

		Assert.Equal(0f, Compare(picture, picture).Value);
		Assert.Equal(0f, Compare(picture, picture, false, false).Value);
	}

	/// <summary>Black bars that the other copy does not have are what the pixel options are for.</summary>
	[Theory]
	[InlineData(256)] // 2.40:1 in 16:9
	[InlineData(409)] // the largest share that costs nothing
	public void Bars_CostNothing(int pixels) {
		FrameDifference bars = Compare(Picture(128), Picture(128, first: pixels, firstBrightness: 0));

		Assert.Equal(0f, bars.Value);
		Assert.Equal((float)pixels / Pixels, bars.HiddenShare);
		Assert.Equal(0f, Compare(Picture(128), Picture(128, first: pixels, firstBrightness: 255)).Value);
	}

	/// <summary>Where a dark picture hides most of the other one, too little is left to tell that they are equal.</summary>
	[Fact]
	public void HidingMore_CountsAsADifference() {
		float half = Compare(Picture(128), Picture(128, first: 512, firstBrightness: 0)).Value;
		float most = Compare(Picture(128), Picture(128, first: 922, firstBrightness: 0)).Value;

		Assert.Equal(0.02f, half, 4); // 10% of the picture too many, 50% of it compared: 0.1 * 0.1 / 0.5
		Assert.Equal(0.5024f, most, 4);
		// Bars on every side that cover 56% of the picture still pass the usual limit of 92%.
		Assert.Equal(0.0371f, Compare(Picture(128), Picture(128, first: 576, firstBrightness: 0)).Value, 4);
		Assert.Equal(1f, Compare(Picture(128), Picture(128, first: 1020, firstBrightness: 0)).Value);
	}

	[Theory]
	[InlineData(0, 32)]    // bars are not equally black in every copy
	[InlineData(0, 255)]   // the same drawing on a black and on a white background
	[InlineData(16, 235)]
	public void BlackIsNotHidden(byte one, byte other) {
		FrameDifference background = Compare(Picture(128, first: 900, firstBrightness: one), Picture(128, first: 900, firstBrightness: other));

		Assert.Equal(0f, background.HiddenShare);
		Assert.Equal(0f, background.Value);
	}

	[Fact]
	public void NothingLeftToCompare_IsNoMatch() {
		Assert.True(float.IsNaN(default(FrameDifference).Value));
		Assert.True(float.IsNaN(Compare(Picture(0), Picture(10)).Value));
		Assert.True(float.IsNaN(Compare(Picture(0), Picture(128)).Value));
		Assert.Equal(0f, Compare(Picture(0), Picture(0), ignoreBlack: false).Value);
	}

	/// <summary>
	/// A frame with a few comparable pixels, which happen to be alike or not, had as much say as a
	/// complete one. Now each pixel has.
	/// </summary>
	[Fact]
	public void AllFramesAreComparedAsOnePicture() {
		FrameDifference video = default;
		video.Add(Picture(100), Picture(110), true, true);
		video.Add(Picture(100, first: 1000, firstBrightness: 0), Picture(200, first: 1000, firstBrightness: 0), true, true);

		Assert.Equal((1024 * 10 + 24 * 100) / 1048f / 256, video.Value, 5);
	}

	/// <summary>Bars that both files have are equal in any two videos. They can be left out by their number.</summary>
	[Fact]
	public void UncountedPixels_DoNotMakePicturesMoreAlike() {
		FrameDifference frames = default, pictures = new(uncounted: 512), nothing = new(uncounted: Pixels);
		for (int frame = 0; frame < 2; frame++) {
			frames.Add(Picture(100, first: 512), Picture(110, first: 512), false, false);
			pictures.Add(Picture(100, first: 512), Picture(110, first: 512), false, false);
			nothing.Add(Picture(0), Picture(0), false, false);
		}

		Assert.Equal(5f / 256, frames.Value, 5);
		Assert.Equal(10f / 256, pictures.Value, 5);
		Assert.Equal(10f / 256 * 2 / 3, pictures.LowestWith(framesLeft: 1), 5);
		Assert.True(float.IsNaN(nothing.Value));
	}

	/// <summary>The comparison stops early when even equal frames could not bring the difference down enough.</summary>
	[Fact]
	public void LowestWith_IsReachedByEqualFramesOnly() {
		var random = new Random(7);
		for (int trial = 0; trial < 20; trial++) {
			FrameDifference video = Compare(Noise(random), Noise(random));
			float lowest = video.LowestWith(framesLeft: 2);
			FrameDifference withEqual = video, withOther = video;
			for (int frame = 0; frame < 2; frame++) {
				withEqual.Add(Picture(128), Picture(128), true, true);
				withOther.Add(Noise(random), Noise(random), true, true);
			}

			Assert.Equal(video.Value, video.LowestWith(framesLeft: 0));
			Assert.Equal(withEqual.Value, lowest);
			Assert.True(withOther.Value > lowest);
		}
		Assert.Equal(0f, Compare(Picture(0), Picture(0)).LowestWith(framesLeft: 1));
		Assert.True(float.IsNaN(Compare(Picture(0), Picture(0)).LowestWith(framesLeft: 0)));
	}

	[Fact]
	public void PixelsAtTheLimits() {
		byte[] img1 = Picture(0x20), img2 = Picture(0xF0); // exactly at the black and at the white limit: left out
		(img1[0], img2[0]) = (0x80, 0x80);
		(img1[1], img2[1]) = (0x21, 0x21); // just above black
		(img1[2], img2[2]) = (0xEF, 0xEF); // just below white

		Assert.Equal(0f, Compare(img1, img2).Value); // three pixels compared, all equal
	}

	[Fact]
	public void DifferentLengths_AreAnError() {
		Assert.Throws<ArgumentException>(() => Compare(new byte[Pixels], new byte[256], true, false));
		Assert.Throws<ArgumentException>(() => Compare(new byte[256], new byte[Pixels], false, false));
	}

	/// <summary>Pins the vectorized path, which is for frames of the usual size, and the plain one to the definition.</summary>
	[Theory]
	[InlineData(false, false)]
	[InlineData(true, false)]
	[InlineData(false, true)]
	[InlineData(true, true)]
	public void MatchesTheDefinition(bool ignoreBlack, bool ignoreWhite) {
		var random = new Random(20260501);
		foreach (int length in new[] { Pixels, 4 * Pixels, 256 }) {
			for (int trial = 0; trial < 8; trial++) {
				byte[] a = Noise(random, length), b = Noise(random, length);
				if (trial % 2 == 1) // values around the limits
					for (int i = 0; i < length; i++)
						(a[i], b[i]) = ((byte)(a[i] / 128 * 0xCF + 0x1E + a[i] % 5), (byte)(b[i] / 128 * 0xCF + 0x1E + b[i] % 5));

				FrameDifference actual = Compare(a, b, ignoreBlack, ignoreWhite);

				var (value, hiddenShare) = Definition(a, b, ignoreBlack, ignoreWhite);
				Assert.Equal(value, actual.Value, 5);
				Assert.Equal(hiddenShare, actual.HiddenShare, 6);
			}
		}

		static (float Value, float HiddenShare) Definition(byte[] a, byte[] b, bool ignoreBlack, bool ignoreWhite) {
			double sum = 0, compared = 0, hidden = 0;
			for (int i = 0; i < a.Length; i++) {
				bool black = a[i] <= 0x20 || b[i] <= 0x20, white = a[i] >= 0xF0 || b[i] >= 0xF0;
				int difference = Math.Abs(a[i] - b[i]);
				if ((ignoreBlack && black) || (ignoreWhite && white)) {
					if (difference > 0x20 && difference < 0xF0 - 0x20)
						hidden++;
				}
				else {
					sum += difference;
					compared++;
				}
			}
			double tooMany = Math.Max(0, hidden - 0.4 * (hidden + compared));
			return ((float)Math.Min(1, (sum / 256 + 0.1 * tooMany) / compared), (float)(hidden / (hidden + compared)));
		}
	}
}
