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

namespace VDF.Core.Tests;

public class SlidingWindowCompareTests {
	[Fact]
	public void SlidingWindowCompare_IdenticalArrays_SimilarityOne() {
		uint[] a = { 0xAAAAAAAA, 0xBBBBBBBB, 0xCCCCCCCC };
		var (similarity, offset) = ScanEngine.SlidingWindowCompare(a, a);
		Assert.Equal(1.0f, similarity);
		Assert.Equal(0, offset);
	}

	[Fact]
	public void SlidingWindowCompare_CompletelyDifferent_LowSimilarity() {
		uint[] shorter = { 0x00000000, 0x00000000 };
		uint[] longer = { 0xFFFFFFFF, 0xFFFFFFFF, 0xFFFFFFFF };
		var (similarity, _) = ScanEngine.SlidingWindowCompare(shorter, longer);
		Assert.Equal(0.0f, similarity);
	}

	[Fact]
	public void SlidingWindowCompare_SubsetAtKnownOffset_FindsCorrectOffset() {
		// Build longer array with the shorter array embedded at offset 2
		uint[] shorter = { 0xDEADBEEF, 0xCAFEBABE };
		uint[] longer = { 0x00000000, 0x11111111, 0xDEADBEEF, 0xCAFEBABE, 0x22222222 };
		var (similarity, offset) = ScanEngine.SlidingWindowCompare(shorter, longer);
		Assert.Equal(1.0f, similarity);
		Assert.Equal(2, offset);
	}

	[Fact]
	public void SlidingWindowCompare_SingleElement() {
		uint[] shorter = { 0xAAAAAAAA };
		uint[] longer = { 0x00000000, 0xAAAAAAAA, 0x00000000 };
		var (similarity, offset) = ScanEngine.SlidingWindowCompare(shorter, longer);
		Assert.Equal(1.0f, similarity);
		Assert.Equal(1, offset);
	}

	[Fact]
	public void SlidingWindowCompare_SameLength_BehavesCorrectly() {
		uint[] a = { 0xAAAAAAAA, 0xBBBBBBBB };
		uint[] b = { 0xAAAAAAAA, 0xBBBBBBBB };
		// Same length: only one position to compare (offset 0)
		var (similarity, offset) = ScanEngine.SlidingWindowCompare(a, b);
		Assert.Equal(1.0f, similarity);
		Assert.Equal(0, offset);
	}

	[Fact]
	public void SlidingWindowCompare_MinSimFiltersLowMatches() {
		// With minSim=0 we should find a low-similarity best match.
		// With a high minSim the result should be the same (just computed faster via early exit).
		uint[] shorter = { 0x00000000, 0x00000000 };
		uint[] longer = { 0x0000000F, 0x0000000F, 0xFFFFFFFF };

		var (simNoMin, offsetNoMin) = ScanEngine.SlidingWindowCompare(shorter, longer);
		var (simWithMin, offsetWithMin) = ScanEngine.SlidingWindowCompare(shorter, longer, minSim: 0f);

		// Both must produce identical results — minSim only affects performance, not correctness
		Assert.Equal(simNoMin, simWithMin);
		Assert.Equal(offsetNoMin, offsetWithMin);
	}

	[Fact]
	public void SlidingWindowCompare_MinSimDoesNotAlterResult() {
		// Embedded match at offset 3 with noise around it.
		// A high minSim should still find the exact match via early exit skipping bad offsets.
		uint[] shorter = { 0xDEADBEEF, 0xCAFEBABE };
		uint[] longer = { 0xFFFFFFFF, 0x11111111, 0x22222222, 0xDEADBEEF, 0xCAFEBABE, 0x33333333 };

		var (sim, offset) = ScanEngine.SlidingWindowCompare(shorter, longer, minSim: 0.9f);
		Assert.Equal(1.0f, sim);
		Assert.Equal(3, offset);
	}

	[Fact]
	public void SlidingWindowCompare_LargeArrays_ExercisesSimdPath() {
		// Arrays large enough to exercise Vector256 (8+ elements) and Vector128 (4+) paths.
		// Embed a 16-element shorter array inside a 32-element longer array at offset 10.
		var rng = new Random(42);
		uint[] longer = new uint[32];
		for (int i = 0; i < longer.Length; i++)
			longer[i] = (uint)rng.Next();

		uint[] shorter = new uint[16];
		Array.Copy(longer, 10, shorter, 0, shorter.Length);

		var (similarity, offset) = ScanEngine.SlidingWindowCompare(shorter, longer);
		Assert.Equal(1.0f, similarity);
		Assert.Equal(10, offset);
	}

	[Fact]
	public void SlidingWindowCompare_LargeArrays_WithMinSim_SameResult() {
		// Same large-array test but with minSim — result must be identical.
		var rng = new Random(42);
		uint[] longer = new uint[32];
		for (int i = 0; i < longer.Length; i++)
			longer[i] = (uint)rng.Next();

		uint[] shorter = new uint[16];
		Array.Copy(longer, 10, shorter, 0, shorter.Length);

		var (sim1, off1) = ScanEngine.SlidingWindowCompare(shorter, longer);
		var (sim2, off2) = ScanEngine.SlidingWindowCompare(shorter, longer, minSim: 0.8f);

		Assert.Equal(sim1, sim2);
		Assert.Equal(off1, off2);
	}

	[Fact]
	public void SlidingWindowCompare_LargeArrays_NearMatch_CorrectSimilarity() {
		// Create a near-match by flipping a few bits in the embedded region.
		var rng = new Random(123);
		uint[] longer = new uint[40];
		for (int i = 0; i < longer.Length; i++)
			longer[i] = (uint)rng.Next();

		uint[] shorter = new uint[20];
		Array.Copy(longer, 15, shorter, 0, shorter.Length);
		// Flip 1 bit in each of the first 4 blocks (4 bits out of 20*32=640 total)
		for (int i = 0; i < 4; i++)
			shorter[i] ^= 1u;

		var (similarity, offset) = ScanEngine.SlidingWindowCompare(shorter, longer);
		Assert.Equal(15, offset);
		// 4 bits differ out of 640: similarity = 1 - 4/640 = 0.99375
		Assert.True(similarity > 0.99f);
		Assert.True(similarity < 1.0f);
	}

	/// <summary>A copy of <paramref name="source"/> with exactly <paramref name="bits"/> bits flipped, spread over the blocks.</summary>
	static uint[] WithFlippedBits(uint[] source, int bits) {
		uint[] copy = (uint[])source.Clone();
		for (int k = 0; k < bits; k++)
			copy[k % copy.Length] ^= 1u << (k / copy.Length);
		return copy;
	}

	/// <summary>
	/// A window differing in exactly the number of bits the threshold allows must be reported,
	/// and must pass the caller's own "similarity >= threshold" check. At 80% on a 5-block
	/// (160-bit) fingerprint that is 32 bits: the old early-exit budget allowed only 31.
	/// </summary>
	[Theory]
	[InlineData(5, 0.80f)]
	[InlineData(10, 0.80f)]
	[InlineData(37, 0.80f)]
	[InlineData(180, 0.80f)]
	[InlineData(7, 0.85f)]
	[InlineData(64, 0.90f)]
	[InlineData(300, 0.95f)]
	public void ExactThresholdMatch_IsReportedAndOneBitMoreIsNot(int blocks, float threshold) {
		var rng = new Random(blocks);
		uint[] clip = new uint[blocks];
		for (int i = 0; i < blocks; i++)
			clip[i] = (uint)rng.Next() | 1u;
		uint[] longer = new uint[blocks + 6];
		for (int i = 0; i < longer.Length; i++)
			longer[i] = ~(uint)rng.Next();

		int capacity = blocks * 32;
		int allowed = ScanEngine.MaxDifferingBits(threshold, capacity);
		Assert.True(1f - (float)allowed / capacity >= threshold);
		Assert.True(1f - (float)(allowed + 1) / capacity < threshold);

		Array.Copy(WithFlippedBits(clip, allowed), 0, longer, 3, blocks);
		var (sim, offset) = ScanEngine.SlidingWindowCompare(clip, longer, threshold);
		Assert.Equal(3, offset);
		Assert.True(sim >= threshold, $"sim {sim} < threshold {threshold}");
		Assert.Equal(1f - (float)allowed / capacity, sim);

		Array.Copy(WithFlippedBits(clip, allowed + 1), 0, longer, 3, blocks);
		var (simOver, _) = ScanEngine.SlidingWindowCompare(clip, longer, threshold);
		Assert.True(simOver < threshold);
	}

	[Fact]
	public void EightyPercentOnAFiveBlockFingerprint_Allows32Bits() {
		Assert.Equal(32, ScanEngine.MaxDifferingBits(0.8f, 160));
	}

	[Fact]
	public void EqualWindows_KeepTheEarliestOffset() {
		uint[] shorter = { 0xDEADBEEF, 0xCAFEBABE };
		uint[] longer = { 0x12345678, 0xDEADBEEF, 0xCAFEBABE, 0xDEADBEEF, 0xCAFEBABE };
		var (sim, offset) = ScanEngine.SlidingWindowCompare(shorter, longer, 0.5f);
		Assert.Equal(1f, sim);
		Assert.Equal(1, offset);
	}

	[Fact]
	public void ThresholdAboveOne_MatchesNothing() {
		uint[] a = { 0xAAAAAAAA, 0xBBBBBBBB };
		Assert.Equal((0f, 0), ScanEngine.SlidingWindowCompare(a, a, 1.01f));
	}
}
