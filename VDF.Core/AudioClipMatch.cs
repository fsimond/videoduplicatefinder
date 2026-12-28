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

using System.Numerics;

namespace VDF.Core {
	/// <summary>
	/// Where a clip's audio fits best into a source, and how much that says. The share of equal bits
	/// alone says little about short, steady or silent audio: noise gives nearly the same fingerprint
	/// block every second, so two recordings of similar noise agree at 80% and more, and two silent
	/// seconds always agree.
	/// </summary>
	/// <param name="Similarity">Share of equal fingerprint bits (0-1).</param>
	/// <param name="OffsetSec">Where the clip starts in the source.</param>
	/// <param name="AboveChance">How far the match goes from what chance explains (0) to identical (1).</param>
	/// <param name="BitsAboveChance">How many bits more than chance explains agree; few in short or steady audio.</param>
	internal readonly record struct AudioClipMatch(float Similarity, double OffsetSec, float AboveChance, float BitsAboveChance) {
		/// <summary>
		/// How far a match has to go from chance to identical. Measured with 5.5 million unrelated
		/// pairs of films, talks, music, birdsong, noise and mostly silent recordings: on similarity
		/// alone one in eight passed whatever its length, and every second one between two hissing old
		/// films. With this and <see cref="MinBitsAboveChance"/> it is one or two in a thousand for
		/// clips of 3-6 seconds, two in ten thousand for 10 seconds and none for 30.
		/// </summary>
		internal const float MinAboveChance = 0.5f;
		/// <summary>How many of its bits (32 per second) a match has to agree in beyond chance.</summary>
		internal const float MinBitsAboveChance = 5f;
		/// <summary>
		/// Below this, better aligned audio does not help: of the clips that only their second,
		/// sub-second look finds, 99% start above it.
		/// </summary>
		const float MinAboveChanceForSecondLook = 0.1f;

		/// <summary>
		/// The best place of <paramref name="clip"/> in <paramref name="source"/>; all zero when no
		/// place reaches <paramref name="minSim"/>.
		/// </summary>
		internal static AudioClipMatch Find(uint[] clip, uint[] source, float minSim = 0f) {
			var (similarity, offset) = ScanEngine.SlidingWindowCompare(clip, source, minSim);
			if (similarity <= 0f)
				return default;
			var (share, bits) = CompareToChance(clip, source.AsSpan(offset, clip.Length));
			return new AudioClipMatch(similarity, offset, share, bits);
		}

		/// <summary>
		/// Compares the agreement of two stretches with the agreement the same blocks would show in
		/// random order, which is what two unrelated recordings of such a sound have in common.
		/// Seconds in which both are silent (block 0) say nothing and are left out.
		/// </summary>
		internal static (float Share, float Bits) CompareToChance(ReadOnlySpan<uint> clip, ReadOnlySpan<uint> source) {
			Span<int> clipOnes = stackalloc int[32];
			Span<int> sourceOnes = stackalloc int[32];
			clipOnes.Clear();
			sourceOnes.Clear();
			int seconds = 0;
			int differing = 0;
			for (int i = 0; i < clip.Length; i++) {
				uint a = clip[i];
				uint b = source[i];
				if ((a | b) == 0)
					continue;
				seconds++;
				differing += BitOperations.PopCount(a ^ b);
				for (int bit = 0; bit < 32; bit++) {
					clipOnes[bit] += (int)(a >> bit & 1);
					sourceOnes[bit] += (int)(b >> bit & 1);
				}
			}
			long pairs = 0; // differing pairs when every second is compared with every other
			for (int bit = 0; bit < 32; bit++)
				pairs += (long)clipOnes[bit] * (seconds - sourceOnes[bit]) + (long)(seconds - clipOnes[bit]) * sourceOnes[bit];
			if (pairs == 0)
				return (0f, 0f);
			double byChance = (double)pairs / seconds;
			return ((float)(1 - differing / byChance), (float)(byChance - differing));
		}

		/// <summary>
		/// Whether this is the same audio: similar enough for the user's threshold, and clearly more
		/// so than unrelated audio of this kind would be.
		/// </summary>
		internal bool IsConvincing(float simThreshold) =>
			Similarity >= simThreshold && AboveChance >= RequiredAboveChance(simThreshold) && BitsAboveChance >= MinBitsAboveChance;

		/// <summary>
		/// Whether an unconvincing match may only be cut between two fingerprint blocks (#935), so
		/// that the clip's audio is worth reading again for a comparison at sub-second offsets.
		/// </summary>
		internal bool IsWorthASecondLook(float simThreshold) =>
			Similarity >= Math.Min(simThreshold, ScanEngine.PartialClipNearMissSimilarity) &&
			AboveChance >= Math.Min(RequiredAboveChance(simThreshold), MinAboveChanceForSecondLook);

		/// <summary>
		/// <see cref="MinAboveChance"/> at the default threshold of 80% and above. Average audio agrees
		/// at about 60% by chance, so half of the way from there to identical is 80%; a lower threshold
		/// asks for a match that much weaker, down to none at 60%.
		/// </summary>
		internal static float RequiredAboveChance(float simThreshold) =>
			Math.Clamp((simThreshold - 0.6f) * 2.5f, 0f, MinAboveChance);
	}
}
