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

using System.Buffers.Binary;
using System.Numerics;
using MemoryPack;

namespace VDF.Core.Utils {
	/// <summary>
	/// Reads the entries of a database file (see DatabaseUtils.SerializeDatabaseStreaming). Each one is checked on
	/// its own, so damage only costs the entries it hit: the reader looks for the next intact one and goes on there.
	/// </summary>
	sealed class DatabaseFileReader(Stream file) {
		internal const int ChecksumSize = sizeof(uint);
		const int EndMark = -1;
		/// <summary>Bytes in front of an entry's data: its length, the number of members and the length of each.</summary>
		const int LongestHeader = sizeof(int) + 1 + MaxMembers * (1 + sizeof(int)), MaxMembers = 249;

		readonly long length = file.Length;
		byte[] buffer = new byte[1 << 20];
		long bufferStart;
		int bufferCount;

		/// <summary>How many places had to be skipped because no intact entry begins there.</summary>
		internal int DamagedPlaces { get; private set; }

		/// <summary>Adds the intact entries from this position on, except those of files that are already in the set.</summary>
		internal void ReadEntries(long position, HashSet<FileEntry> entries) {
			while (!IsEnd(position)) {
				if (TryReadEntry(position, out FileEntry? entry, out int size)) {
					entries.Add(entry!);
					position += size;
					continue;
				}
				DamagedPlaces++;
				do {
					if (++position >= length)
						return;
				} while (!TryReadEntry(position, out _, out _) && !IsEnd(position));
			}
		}

		/// <summary>The end mark only counts where the file ends: a damaged place can look like one.</summary>
		bool IsEnd(long position) => position == length - sizeof(int) && BinaryPrimitives.ReadInt32LittleEndian(Peek(position, sizeof(int))) == EndMark;

		bool TryReadEntry(long position, out FileEntry? entry, out int size) {
			entry = null;
			size = 0;
			ReadOnlySpan<byte> start = Peek(position, LongestHeader);
			if (start.Length <= sizeof(int))
				return false;
			int stored = BinaryPrimitives.ReadInt32LittleEndian(start);
			if (stored <= 0 || stored > length - position - sizeof(int))
				return false;
			long expected = LengthFromHeader(start[sizeof(int)..]);
			bool hasChecksum = stored == expected + ChecksumSize; // older versions wrote none
			if (expected < 0 || !hasChecksum && stored != expected)
				return false;

			ReadOnlySpan<byte> data = Peek(position + sizeof(int), stored);
			ReadOnlySpan<byte> payload = data[..(int)expected];
			if (hasChecksum && BinaryPrimitives.ReadUInt32LittleEndian(data[payload.Length..]) != Checksum(payload))
				return false;
			try {
				if (MemoryPackSerializer.Deserialize(payload, ref entry) != payload.Length || string.IsNullOrEmpty(entry?._Path))
					return false;
			}
			catch (Exception) { // without a checksum, only this tells that it is damaged
				return false;
			}
			size = sizeof(int) + stored;
			return true;
		}

		/// <summary>
		/// The length of an entry according to its own header, or -1 without a valid one. MemoryPack writes the number of
		/// members and the length of each: in one byte, or behind a code byte in two or four.
		/// </summary>
		static long LengthFromHeader(ReadOnlySpan<byte> header) {
			const sbyte Int16Code = -124, Int32Code = -126;
			int members = header[0], position = 1;
			if (members is 0 or > MaxMembers)
				return -1;
			long sum = 0;
			for (int i = 0; i < members; i++) {
				if (position + 1 + sizeof(int) > header.Length)
					return -1;
				int member = (sbyte)header[position++];
				if (member == Int16Code) {
					member = BinaryPrimitives.ReadInt16LittleEndian(header[position..]);
					position += sizeof(short);
				}
				else if (member == Int32Code) {
					member = BinaryPrimitives.ReadInt32LittleEndian(header[position..]);
					position += sizeof(int);
				}
				if (member < 0)
					return -1;
				sum += member;
			}
			return position + sum;
		}

		/// <summary>CRC-32C, which today's processors compute at several GB per second.</summary>
		internal static uint Checksum(ReadOnlySpan<byte> data) {
			uint crc = uint.MaxValue;
			for (; data.Length >= sizeof(ulong); data = data[sizeof(ulong)..])
				crc = BitOperations.Crc32C(crc, BinaryPrimitives.ReadUInt64LittleEndian(data));
			foreach (byte b in data)
				crc = BitOperations.Crc32C(crc, b);
			return ~crc;
		}

		/// <summary>The bytes at this position, fewer at the end of the file.</summary>
		internal ReadOnlySpan<byte> Peek(long position, int count) {
			count = (int)Math.Min(count, length - position);
			if (position < bufferStart || position + count > bufferStart + bufferCount)
				Fill(position, count);
			return buffer.AsSpan((int)(position - bufferStart), count);
		}

		void Fill(long position, int count) {
			const int BlockSize = 1 << 16;
			if (buffer.Length < count)
				buffer = new byte[count];
			bufferStart = position;
			bufferCount = (int)Math.Min(buffer.Length, length - position);
			for (int done = 0; done < bufferCount; done += BlockSize) {
				Span<byte> block = buffer.AsSpan(done, Math.Min(BlockSize, bufferCount - done));
				try {
					file.Position = position + done;
					file.ReadExactly(block);
				}
				catch (IOException e) when (IsBadPlace(e)) {
					block.Clear(); // what was here does not pass the check of its entry
				}
			}
		}

		/// <summary>The disk cannot read this place of the file any more. Other errors, like a lost network drive, are not damage.</summary>
		static bool IsBadPlace(IOException e) => e is EndOfStreamException || (OperatingSystem.IsWindows()
			? (e.HResult & 0xFFFF) is 23 or 27 or 483 or 1117 // ERROR_CRC, ERROR_SECTOR_NOT_FOUND, ERROR_DEVICE_HARDWARE_ERROR, ERROR_IO_DEVICE
			: e.HResult is 5); // EIO
	}
}
