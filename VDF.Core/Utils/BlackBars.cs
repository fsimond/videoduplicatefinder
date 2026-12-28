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

using System.Linq;
using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;

namespace VDF.Core.Utils {
	/// <summary>
	/// Where the picture lies in the 32x32 pixels of a frame, inside black bars. The edges rarely fall on
	/// a whole pixel: the bars of a 2.39:1 film in a 16:9 video end after 4.1 of them.
	/// </summary>
	readonly record struct PictureArea(float Top, float Bottom, float Left, float Right) {
		const int Side = GrayBytesUtils.Side;
		/// <summary>So close together, the edges of two pictures make no difference.</summary>
		const float NearDistance = 0.25f;
		/// <summary>A phone held upright films 7.7 pixels of a 16:9 video.</summary>
		const float SmallestSide = 6f;

		internal static readonly PictureArea Whole = new(0, Side, 0, Side);

		/// <summary>Whether so little of the frame shows the picture that it says nothing without the bars.</summary>
		internal bool IsTooSmall => Bottom - Top < SmallestSide || Right - Left < SmallestSide;

		internal PictureArea Flipped => this with { Left = Side - Right, Right = Side - Left };

		/// <summary>Any two areas have an order, the smaller one first, whichever of two files is asked about.</summary>
		internal bool ComesBefore(PictureArea other) =>
			((Bottom - Top) * (Right - Left), Top, Left).CompareTo(((other.Bottom - other.Top) * (other.Right - other.Left), other.Top, other.Left)) < 0;

		internal bool IsNear(PictureArea other) =>
			Math.Abs(Top - other.Top) <= NearDistance && Math.Abs(Bottom - other.Bottom) <= NearDistance &&
			Math.Abs(Left - other.Left) <= NearDistance && Math.Abs(Right - other.Right) <= NearDistance;

		/// <summary>How many pixels of a frame are black bars in both files.</summary>
		internal static int CountSharedBars(PictureArea a, PictureArea b) {
			var both = new PictureArea(Math.Max(a.Top, b.Top), Math.Min(a.Bottom, b.Bottom), Math.Max(a.Left, b.Left), Math.Min(a.Right, b.Right));
			return Side * Side - a.CountPixels() - b.CountPixels() + both.CountPixels();
		}

		/// <summary>The pixels that show the picture, if only in part.</summary>
		int CountPixels() =>
			Math.Max((int)MathF.Ceiling(Bottom) - (int)Top, 0) * Math.Max((int)MathF.Ceiling(Right) - (int)Left, 0);
	}

	/// <summary>The picture in the frames of a file, without the black bars around it.</summary>
	sealed class PictureInBars {
		/// <summary>How many of the 128 bits per frame can differ when two pictures look alike. In unrelated ones, about half do.</summary>
		const int MostDifferentBits = 34;
		/// <summary>The same for two pictures of a video up to half a second apart. Few of them differ more, but two of three unrelated ones do.</summary>
		const int MostDifferentBitsMomentsApart = 60;

		readonly byte[]?[] frames;
		internal readonly PictureArea Area;
		/// <summary>With the bars, the frames are as dark as those of a video that is left out for that.</summary>
		internal readonly bool TooDarkWithBars;
		readonly Sketch[] sketches;
		Sketch[]? flippedSketches;

		internal PictureInBars(byte[]?[] frames) {
			this.frames = frames;
			Area = BlackBars.Find(frames);
			TooDarkWithBars = HasBars && !frames.Any(frame => frame != null && GrayBytesUtils.VerifyGrayScaleValues(frame));
			sketches = MakeSketches(flipped: false);
		}

		internal bool HasBars => Area != PictureArea.Whole;

		/// <summary>
		/// Whether two pictures have anything in common without their bars. This settles nearly every pair of
		/// different videos in no time. And it keeps them apart where comparing pixels does not: when most of
		/// both frames is bars, or when the pictures are so dark or so bright that few pixels are compared.
		/// </summary>
		internal static bool LookAlike(PictureInBars a, bool flipped, PictureInBars b) =>
			CountDifferentBits(a, flipped, b) <= MostDifferentBits;

		/// <summary>Whether two pictures have so much in common that they may show the same scene at slightly different moments.</summary>
		internal static bool MayBeMomentsApart(PictureInBars a, bool flipped, PictureInBars b) =>
			CountDifferentBits(a, flipped, b) <= MostDifferentBitsMomentsApart;

		/// <summary>How many of the 128 bits per frame differ on average.</summary>
		static float CountDifferentBits(PictureInBars a, bool flipped, PictureInBars b) {
			Sketch[] sketchesA = flipped ? a.flippedSketches ??= a.MakeSketches(flipped: true) : a.sketches;
			int differentBits = 0, compared = 0;
			for (int j = 0; j < sketchesA.Length; j++) {
				Sketch x = sketchesA[j], y = b.sketches[j];
				if (x.PHash == 0 || y.PHash == 0)
					continue;
				differentBits += BitOperations.PopCount(x.PHash ^ y.PHash) + BitOperations.PopCount(x.Blocks ^ y.Blocks);
				compared++;
			}
			return compared == 0 ? float.MaxValue : (float)differentBits / compared;
		}

		Sketch[] MakeSketches(bool flipped) => Array.ConvertAll(frames, frame => {
			if (frame == null)
				return default;
			byte[] picture = HasBars ? BlackBars.CutOff(frame, Area) : frame;
			return Sketch.Of(flipped ? GrayBytesUtils.FlipGrayScale(picture) : picture);
		});

		/// <summary>
		/// The shapes in a picture, however bright it is and however much contrast it has. The pHash is best
		/// at pictures with much detail. In soft ones, most of its bits depend on noise, but not the blocks.
		/// </summary>
		/// <param name="PHash">0 where a frame is missing.</param>
		/// <param name="Blocks">Which of 8x8 parts are brighter than the average.</param>
		readonly record struct Sketch(ulong PHash, ulong Blocks) {
			internal static Sketch Of(byte[] picture) {
				const int Side = GrayBytesUtils.Side, BlocksPerSide = 8, BlockSide = Side / BlocksPerSide;
				Span<int> sums = stackalloc int[BlocksPerSide * BlocksPerSide];
				sums.Clear();
				for (int i = 0; i < picture.Length; i++)
					sums[i / Side / BlockSide * BlocksPerSide + i % Side / BlockSide] += picture[i];
				int all = TensorPrimitives.Sum(sums);
				ulong blocks = 0;
				for (int i = 0; i < sums.Length; i++)
					if (sums[i] * sums.Length > all)
						blocks |= 1ul << i;
				return new(pHash.PerceptualHash.ComputePHashFromGray32x32(picture), blocks);
			}
		}
	}

	/// <summary>What the black bars of two files, at least one of which has some, mean for comparing them.</summary>
	readonly struct BarsOfPair(PictureInBars a, bool flipped, PictureInBars b) {
		internal readonly PictureArea AreaA = flipped ? a.Area.Flipped : a.Area, AreaB = b.Area;

		/// <summary>Whether the pictures inside the bars have anything in common.</summary>
		internal bool LookAlike => PictureInBars.LookAlike(a, flipped, b);

		/// <summary>
		/// Whether the files match when their frames do, bars and all. Frames that are dark because of their
		/// bars look like those of any other dark video, so there the pictures must have something in common.
		/// </summary>
		internal bool ComparesFrames => !a.TooDarkWithBars && !b.TooDarkWithBars || LookAlike;

		/// <summary>
		/// How many pixels of the frames do not count, because both files have a bar there: they are equal in
		/// any two videos. That makes no difference to pictures that look alike, nor when black is ignored.
		/// </summary>
		internal int GetUncounted(bool ignoreBlackPixels) =>
			ignoreBlackPixels || LookAlike ? 0 : PictureArea.CountSharedBars(AreaA, AreaB);

		/// <summary>Whether the files can still match by the pictures alone when their frames do not.</summary>
		internal bool ComparesPictures => !AreaA.IsNear(AreaB) && !AreaA.IsTooSmall && !AreaB.IsTooSmall && LookAlike;
	}

	/// <summary>
	/// Finds the black bars around the picture of a video or image and cuts them off. In a copy with bars,
	/// the same picture fills fewer of the 32x32 pixels of a frame, so that pixel by pixel it has little in
	/// common with a copy without them. All of this works on the stored frames: no file is read again.
	/// </summary>
	static class BlackBars {
		const int Side = GrayBytesUtils.Side;
		/// <summary>Bars come in pairs, and both must be at least this thick. Those of a 1.85:1 film are 0.6 pixels.</summary>
		const float ThinnestBar = 0.35f;
		/// <summary>A bar may have subtitles or a logo in it, as long as this much of it is black.</summary>
		const float BlackShareOfBar = 0.75f;
		/// <summary>How far an edge can be from where it was found (<see cref="MoveEdges"/>).</summary>
		const float FurthestMove = 2f;

		/// <summary>The area all frames show their picture in. <see cref="PictureArea.Whole"/> when there are no bars.</summary>
		internal static PictureArea Find(IEnumerable<byte[]?> frames) {
			Span<byte> brightest = stackalloc byte[Side * Side];
			Span<int> rowSums = stackalloc int[Side], columnSums = stackalloc int[Side];
			Span<int> brightInRow = stackalloc int[Side], brightInColumn = stackalloc int[Side];
			brightest.Clear();
			rowSums.Clear();
			columnSums.Clear();
			brightInRow.Clear();
			brightInColumn.Clear();
			foreach (byte[]? frame in frames) {
				if (frame == null)
					continue;
				TensorPrimitives.Max(brightest, frame, brightest);
				for (int i = 0; i < frame.Length; i++) {
					rowSums[i / Side] += frame[i];
					columnSums[i % Side] += frame[i];
				}
			}
			// Dark scenes have black edges too, so a bar must be black in every frame.
			for (int i = 0; i < brightest.Length; i++) {
				if (brightest[i] > GrayBytesUtils.BlackPixelLimit) {
					brightInRow[i / Side]++;
					brightInColumn[i % Side]++;
				}
			}
			var (top, bottom) = FindPair(rowSums, brightInRow);
			var (left, right) = FindPair(columnSums, brightInColumn);
			return new(top, bottom, left, right);
		}

		/// <summary>The edges of the bars above and below the picture, or of those left and right of it with columns for rows.</summary>
		static (float From, float To) FindPair(Span<int> rowSums, ReadOnlySpan<int> brightInRow) {
			int above = brightInRow.IndexOfAnyExcept(0), below = Side - 1 - brightInRow.LastIndexOfAnyExcept(0);
			if (above < 0)
				return (0, Side); // nothing but black
			float from = FindEdge(rowSums, above);
			rowSums.Reverse();
			float to = Side - FindEdge(rowSums, below);

			// Bars are nearly always equally high, so one that seems lower than the other may have text in it.
			if (above > below + 1 && IsMostlyBlack(brightInRow[^above..]))
				to = Side - from;
			else if (below > above + 1 && IsMostlyBlack(brightInRow[..below]))
				from = Side - to;

			// A picture of less than two rows may contain no whole one.
			bool hasBars = from >= ThinnestBar && Side - to >= ThinnestBar && to - from >= 2;
			return hasBars ? (from, to) : (0, Side);
		}

		static bool IsMostlyBlack(ReadOnlySpan<int> brightInRow) =>
			TensorPrimitives.Sum(brightInRow) <= (1f - BlackShareOfBar) * Side * brightInRow.Length;

		/// <summary>
		/// Where the picture begins after this many black rows. How bright the first row of the picture is,
		/// compared with the next ones, tells how much of it the bar covers.
		/// </summary>
		static float FindEdge(ReadOnlySpan<int> rowSums, int blackRows) {
			if (blackRows > Side - 3)
				return blackRows;
			float full = Math.Max(rowSums[blackRows + 1], rowSums[blackRows + 2]);
			if (full == 0f)
				return blackRows;
			float shown = Math.Min(rowSums[blackRows] / full, 1f);
			if (shown > 0.9f && blackRows > 0)
				shown += Math.Min(rowSums[blackRows - 1] / full, 1f); // a sliver of the picture can still count as black
			return blackRows + 1 - shown;
		}

		/// <summary>
		/// Whether all frames are too dark to be compared. Bars above and below a picture or on both sides of
		/// it do not make it dark. Black on all four sides does: many videos show a small logo or text only.
		/// </summary>
		internal static bool AreTooDark(IReadOnlyCollection<byte[]> frames) {
			if (frames.Any(frame => GrayBytesUtils.VerifyGrayScaleValues(frame)))
				return false;
			PictureArea area = Find(frames);
			bool aboveAndBelow = area.Top > 0, onBothSides = area.Left > 0;
			if (aboveAndBelow == onBothSides || area.IsTooSmall)
				return true;
			return !frames.Any(frame => GrayBytesUtils.VerifyGrayScaleValues(CutOff(frame, area)));
		}

		/// <summary>The frame without its bars, the picture enlarged to the full size.</summary>
		internal static byte[] CutOff(byte[] frame, PictureArea area) {
			matricesInUse = 0;
			return ToFrame(CutOff(ToMatrix(frame), area));
		}

		static float[] CutOff(float[] picture, PictureArea area) =>
			Resample(picture, Enlarge(area.Top, area.Bottom), Enlarge(area.Left, area.Right));

		/// <summary>
		/// The frames of two files without their bars, as alike as cutting them off allows. In 32x32 pixels
		/// the edges can only be estimated, so they are moved to where the two pictures fit best, those of the
		/// smaller one first. And as a smaller picture has less detail, the other one loses as much. Null
		/// where a file has no frame.
		/// </summary>
		internal static (byte[]?[] A, byte[]?[] B) CutOff(byte[]?[] framesA, PictureArea areaA, byte[]?[] framesB, PictureArea areaB) {
			if (areaB.ComesBefore(areaA)) {
				var (b, a) = CutOff(framesB, areaB, framesA, areaA);
				return (a, b);
			}
			matricesInUse = 0;
			int[] shared = Enumerable.Range(0, framesA.Length).Where(j => framesA[j] != null && framesB[j] != null).ToArray();
			float[][] picturesA = Array.ConvertAll(shared, j => ToMatrix(framesA[j]!));
			float[][] picturesB = Array.ConvertAll(shared, j => ToMatrix(framesB[j]!));
			areaA = MoveEdges(picturesA, areaA, Array.ConvertAll(picturesB, picture => CutOff(picture, areaB)));
			if (areaB != PictureArea.Whole)
				areaB = MoveEdges(picturesB, areaB, Array.ConvertAll(picturesA, picture => CutOff(picture, areaA)));

			float[]? rowsB = Enlarge(areaB.Top, areaB.Bottom), columnsB = Enlarge(areaB.Left, areaB.Right);
			float[]? rowsA = Combine(LoseDetail(areaB.Top, areaB.Bottom), Enlarge(areaA.Top, areaA.Bottom));
			float[]? columnsA = Combine(LoseDetail(areaB.Left, areaB.Right), Enlarge(areaA.Left, areaA.Right));
			rowsB = Combine(LoseDetail(areaA.Top, areaA.Bottom), rowsB);
			columnsB = Combine(LoseDetail(areaA.Left, areaA.Right), columnsB);
			byte[]?[] resultA = new byte[framesA.Length][], resultB = new byte[framesB.Length][];
			for (int i = 0; i < shared.Length; i++) {
				resultA[shared[i]] = ToFrame(Resample(picturesA[i], rowsA, columnsA));
				resultB[shared[i]] = ToFrame(Resample(picturesB[i], rowsB, columnsB));
			}
			return (resultA, resultB);
		}

		/// <summary>The area whose picture fits the other one best, in smaller and smaller steps from where it was found.</summary>
		static PictureArea MoveEdges(float[][] pictures, PictureArea found, float[][] others) {
			PictureArea area = found;
			bool moveRows = found.Top > 0, moveColumns = found.Left > 0;
			float[][] turnedOthers = moveColumns ? Array.ConvertAll(others, Turn) : [];
			int inUse = matricesInUse;
			foreach (float step in (ReadOnlySpan<float>)[0.5f, 0.25f, 0.125f]) {
				matricesInUse = inUse; // those of the last step are not needed any more
				if (moveRows) {
					float[]? columns = Enlarge(area.Left, area.Right);
					float[][] cut = Array.ConvertAll(pictures, picture => Resample(picture, null, columns));
					var (top, bottom) = MovePair(cut, others, (area.Top, area.Bottom), (found.Top, found.Bottom), step);
					area = area with { Top = top, Bottom = bottom };
				}
				if (moveColumns) {
					float[]? rows = Enlarge(area.Top, area.Bottom);
					float[][] cut = Array.ConvertAll(pictures, picture => Turn(Resample(picture, rows, null)));
					var (left, right) = MovePair(cut, turnedOthers, (area.Left, area.Right), (found.Left, found.Right), step);
					area = area with { Left = left, Right = right };
				}
			}
			return area;
		}

		static (float From, float To) MovePair(float[][] pictures, float[][] others, (float From, float To) edges, (float From, float To) found, float step) {
			float least = GetDifference(pictures, others, edges.From, edges.To);
			foreach (var (from, to) in (ReadOnlySpan<(float, float)>)[(-step, 0), (step, 0), (0, -step), (0, step)]) {
				while (true) {
					var moved = (From: edges.From + from, To: edges.To + to);
					if (moved.From < 0 || moved.To > Side || Math.Abs(moved.From - found.From) > FurthestMove || Math.Abs(moved.To - found.To) > FurthestMove)
						break;
					float difference = GetDifference(pictures, others, moved.From, moved.To);
					if (difference >= least)
						break;
					(edges, least) = (moved, difference);
				}
			}
			return edges;
		}

		/// <summary>How much the pictures differ from the others with the rows between two edges enlarged to all 32.</summary>
		static float GetDifference(float[][] pictures, float[][] others, float from, float to) {
			Span<int> sources = stackalloc int[4];
			Span<float> weights = stackalloc float[4];
			Vector<float> sum = default;
			for (int row = 0; row < Side; row++) {
				GetSources(row, from, to, sources, weights);
				for (int i = 0; i < pictures.Length; i++) {
					ReadOnlySpan<Vector<float>> row0 = Row(pictures[i], sources[0]), row1 = Row(pictures[i], sources[1]),
						row2 = Row(pictures[i], sources[2]), row3 = Row(pictures[i], sources[3]), other = Row(others[i], row);
					for (int j = 0; j < other.Length; j++)
						sum += Vector.Abs(weights[0] * row0[j] + weights[1] * row1[j] + weights[2] * row2[j] + weights[3] * row3[j] - other[j]);
				}
			}
			return Vector.Sum(sum);
		}

		/// <summary>
		/// The four rows between two edges, and their weights, that make up a row when all of them are
		/// enlarged to 32 (Catmull-Rom). A row that a bar covers in part is too dark, so the next one inside
		/// stands in for it.
		/// </summary>
		static void GetSources(int row, float from, float to, Span<int> sources, Span<float> weights) {
			float at = from + (row + 0.5f) * (to - from) / Side - 0.5f;
			int before = (int)MathF.Floor(at), first = (int)MathF.Ceiling(from), last = (int)to - 1;
			for (int i = 0; i < 4; i++)
				sources[i] = Math.Clamp(before - 1 + i, first, last);
			float t = at - before;
			weights[0] = ((-0.5f * t + 1f) * t - 0.5f) * t;
			weights[1] = (1.5f * t - 2.5f) * t * t + 1f;
			weights[2] = ((-1.5f * t + 2f) * t + 0.5f) * t;
			weights[3] = (0.5f * t - 0.5f) * t * t;
		}

		// Pictures are matrices of 32x32 numbers, stored row by row, and so are the weights that make new rows
		// out of all old ones. For the columns, the picture is turned so that they are its rows. Weights that
		// change nothing are null, so that no time is spent on a direction without bars.

		// Every thread uses its matrices again for the next files. With new ones for each pair, the garbage
		// collector would stop all threads again and again. So each internal method that needs some starts by
		// setting matricesInUse to 0.
		[ThreadStatic]
		static List<float[]>? matrices;
		[ThreadStatic]
		static int matricesInUse;

		static float[] NewMatrix() {
			matrices ??= [];
			if (matricesInUse == matrices.Count)
				matrices.Add(new float[Side * Side]);
			float[] matrix = matrices[matricesInUse++];
			Array.Clear(matrix);
			return matrix;
		}

		/// <summary>Weights that enlarge the rows between two edges to all 32.</summary>
		static float[]? Enlarge(float from, float to) {
			if (from == 0 && to == Side)
				return null;
			float[] result = NewMatrix();
			Span<int> sources = stackalloc int[4];
			Span<float> weights = stackalloc float[4];
			for (int row = 0; row < Side; row++) {
				GetSources(row, from, to, sources, weights);
				for (int i = 0; i < 4; i++)
					result[row * Side + sources[i]] += weights[i];
			}
			return result;
		}

		/// <summary>Weights that take as much detail from a picture as squeezing it between two edges does.</summary>
		static float[]? LoseDetail(float from, float to) {
			if (Enlarge(from, to) is not { } enlarge)
				return null;
			float[] squeeze = NewMatrix();
			float scale = Side / (to - from);
			for (int row = 0; row < Side; row++) {
				float start = Math.Max((row - from) * scale, 0), end = Math.Min((row + 1 - from) * scale, Side);
				for (int source = (int)start; source < end; source++)
					squeeze[row * Side + source] = (Math.Min(source + 1, end) - Math.Max(source, start)) / (end - start);
			}
			return Multiply(enlarge, squeeze);
		}

		/// <summary>One set of weights for both, <paramref name="first"/> being applied first.</summary>
		static float[]? Combine(float[]? second, float[]? first) =>
			second == null ? first : first == null ? second : Multiply(second, first);

		static float[] Resample(float[] picture, float[]? rows, float[]? columns) {
			if (rows != null)
				picture = Multiply(rows, picture);
			return columns == null ? picture : Turn(Multiply(columns, Turn(picture)));
		}

		static float[] Multiply(float[] weights, float[] picture) {
			float[] result = NewMatrix();
			for (int row = 0; row < Side; row++) {
				Span<Vector<float>> to = Row(result, row);
				for (int source = 0; source < Side; source++) {
					float weight = weights[row * Side + source];
					if (weight == 0f)
						continue;
					ReadOnlySpan<Vector<float>> from = Row(picture, source);
					for (int i = 0; i < to.Length; i++)
						to[i] += weight * from[i];
				}
			}
			return result;
		}

		static Span<Vector<float>> Row(float[] matrix, int row) => MemoryMarshal.Cast<float, Vector<float>>(matrix.AsSpan(row * Side, Side));

		static float[] Turn(float[] matrix) {
			float[] result = NewMatrix();
			for (int row = 0; row < Side; row++)
				for (int column = 0; column < Side; column++)
					result[column * Side + row] = matrix[row * Side + column];
			return result;
		}

		static float[] ToMatrix(byte[] frame) {
			float[] result = NewMatrix();
			TensorPrimitives.ConvertChecked<byte, float>(frame, result);
			return result;
		}

		static byte[] ToFrame(float[] matrix) {
			var result = new byte[Side * Side];
			Span<float> rounded = stackalloc float[Side * Side];
			TensorPrimitives.Round(matrix, rounded);
			TensorPrimitives.ConvertSaturating<float, byte>(rounded, result);
			return result;
		}
	}
}
