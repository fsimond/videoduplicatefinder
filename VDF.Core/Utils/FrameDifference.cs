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
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace VDF.Core.Utils {
	/// <summary>
	/// How much two videos (or images) differ, added up frame by frame. The pixels of all frames
	/// count as one picture: a frame that leaves little to compare has little say then, where an
	/// average over the frames let it decide as much as the others.
	/// </summary>
	/// <remarks>
	/// Leaving out black or white pixels is meant for bars and borders, which are black in one copy
	/// and part of the picture in the other. But the dark and bright areas of two unrelated pictures
	/// drop out just the same, and what is left can be too little to tell them apart. That is why
	/// pixels that were left out although they differ are counted as hidden. Once they make up more
	/// of the picture than the bars of most films do, each further one counts as a small difference.
	/// </remarks>
	struct FrameDifference {
		/// <summary>Share of the picture that may be hidden at no cost.</summary>
		internal const float FreeHiddenShare = 0.4f;
		/// <summary>What each hidden pixel beyond that counts as, on the scale of <see cref="Value"/>.</summary>
		const float HiddenPixelDifference = 0.1f;
		/// <summary>Black bars are not equally black in every copy; that hides nothing.</summary>
		const byte MinHiddenDifference = GrayBytesUtils.BlackPixelLimit + 1;
		/// <summary>Neither does black against white: the same drawing on a dark and on a bright background.</summary>
		const byte MaxHiddenDifference = GrayBytesUtils.WhitePixelLimit - GrayBytesUtils.BlackPixelLimit - 1;

		readonly int uncounted;
		long sum;
		int compared, hidden;

		/// <param name="uncounted">How many pixels of every frame to leave out, equal in both files (<see cref="BarsOfPair.GetUncounted"/>).</param>
		internal FrameDifference(int uncounted) => this.uncounted = uncounted;

		/// <summary>From 0 for equal pictures to 1; NaN when every pixel was left out.</summary>
		internal readonly float Value => ValueWith(0);

		/// <summary>How much of the picture differs but was left out.</summary>
		internal readonly float HiddenShare => hidden == 0 ? 0f : (float)hidden / (hidden + compared);

		/// <summary>The lowest <see cref="Value"/> that is still possible with this many more frames.</summary>
		internal readonly float LowestWith(int framesLeft) => ValueWith(framesLeft * (GrayBytesUtils.GrayByteValueLength - uncounted));

		readonly float ValueWith(int equalPixels) {
			int pixels = compared + equalPixels;
			if (pixels <= 0)
				return float.NaN;
			float difference = (float)sum / pixels / GrayBytesUtils.BrightnessScalePerPixel;
			float hiddenTooMany = hidden - FreeHiddenShare * (hidden + pixels);
			if (hiddenTooMany > 0)
				difference += hiddenTooMany * HiddenPixelDifference / pixels;
			return Math.Min(difference, 1f);
		}

		internal void Add(byte[] img1, byte[] img2, bool ignoreBlackPixels, bool ignoreWhitePixels) {
			compared -= uncounted;
			if (!ignoreBlackPixels && !ignoreWhitePixels) {
				sum += GrayBytesUtils.SumOfDifferences(img1, img2);
				compared += img1.Length;
				return;
			}
			GrayBytesUtils.ThrowIfLengthMismatch(img1, img2);

			if (Avx2.IsSupported && img1.Length == GrayBytesUtils.GrayByteValueLength) {
				var black = Vector256.Create(GrayBytesUtils.BlackPixelLimit);
				var white = Vector256.Create(GrayBytesUtils.WhitePixelLimit);
				var minHidden = Vector256.Create(MinHiddenDifference);
				var hiddenRange = Vector256.Create((byte)(MaxHiddenDifference - MinHiddenDifference));
				var sums = Vector256<ulong>.Zero; // 64-bit lanes cannot overflow (#810)
				Vector256<byte> leftOutCounts = default, hiddenCounts = default; // nor can these: a frame is 32 vectors
				ReadOnlySpan<Vector256<byte>> vectors1 = MemoryMarshal.Cast<byte, Vector256<byte>>(img1);
				ReadOnlySpan<Vector256<byte>> vectors2 = MemoryMarshal.Cast<byte, Vector256<byte>>(img2);
				for (int i = 0; i < vectors1.Length; i++) {
					var darker = Vector256.Min(vectors1[i], vectors2[i]);
					var brighter = Vector256.Max(vectors1[i], vectors2[i]);
					var difference = brighter - darker;
					var leftOut = Vector256<byte>.Zero;
					if (ignoreBlackPixels)
						leftOut |= Vector256.LessThanOrEqual(darker, black);
					if (ignoreWhitePixels)
						leftOut |= Vector256.GreaterThanOrEqual(brighter, white);
					sums += Avx2.SumAbsoluteDifferences(Vector256.AndNot(difference, leftOut), Vector256<byte>.Zero).AsUInt64();
					leftOutCounts -= leftOut; // true is -1
					// Below the minimum the subtraction wraps around, so that one comparison checks both limits.
					var differs = Vector256.LessThanOrEqual(difference - minHidden, hiddenRange);
					hiddenCounts -= leftOut & differs;
				}
				sum += (long)Vector256.Sum(sums);
				compared += img1.Length - Sum(leftOutCounts);
				hidden += Sum(hiddenCounts);
				return;

				static int Sum(Vector256<byte> counts) =>
					(int)Vector256.Sum(Avx2.SumAbsoluteDifferences(counts, Vector256<byte>.Zero).AsUInt64());
			}

			for (int i = 0; i < img1.Length; i++) {
				byte darker = Math.Min(img1[i], img2[i]), brighter = Math.Max(img1[i], img2[i]);
				int difference = brighter - darker;
				if ((ignoreBlackPixels && darker <= GrayBytesUtils.BlackPixelLimit) || (ignoreWhitePixels && brighter >= GrayBytesUtils.WhitePixelLimit)) {
					if (difference is >= MinHiddenDifference and <= MaxHiddenDifference)
						hidden++;
				}
				else {
					sum += difference;
					compared++;
				}
			}
		}
	}
}
