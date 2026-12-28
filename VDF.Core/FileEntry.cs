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

using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using MemoryPack;
using VDF.Core.Utils;

namespace VDF.Core {

	// Persisted in the scan database and the sampled AI embedding cache. Add a new
	// value if a future decoder policy changes which pixels or frame are sampled.
	public enum VideoSamplingMode : byte { Unversioned, FullDecode, FastDecode, FullDecodeV2, FastDecodeV2, FullDecodeV3, FastDecodeV3 }

	[MemoryPackable(GenerateType.VersionTolerant)]
	[DebuggerDisplay("{" + nameof(_Path) + ",nq}")]
	public partial class FileEntry {
#pragma warning disable CS8618 // Non-nullable field is uninitialized.
		[MemoryPackConstructor]
		public FileEntry() { }
#pragma warning restore CS8618 // Non-nullable field is uninitialized.
		public FileEntry(string file) : this(new FileInfo(file)) { }
		public FileEntry(FileInfo fileInfo) {
			_Path = fileInfo.FullName;
			Folder = fileInfo.Directory?.FullName ?? string.Empty;
			var extension = fileInfo.Extension;
			IsImage = FileUtils.ImageExtensions.Any(x => extension.EndsWith(x, StringComparison.OrdinalIgnoreCase));
			DateCreated = fileInfo.CreationTimeUtc;
			DateModified = fileInfo.LastWriteTimeUtc;
			FileSize = fileInfo.Length;
			// Attributes are already populated on enumerated FileInfos, so stamping the
			// reparse flag here is free and spares the scan a per-file syscall later.
			FileAttributes attributes = fileInfo.Attributes;
			if (attributes != (FileAttributes)(-1)) {
				Flags.Set(EntryFlags.ReparsePoint, (attributes & FileAttributes.ReparsePoint) != 0);
				Flags.Set(EntryFlags.ReparsePointChecked);
			}
		}

		/// <summary>
		/// A key for looking an entry up in the database by path, built without touching the
		/// file system. <see cref="FileEntry(string)"/> reads the file's size and dates, so it
		/// throws for a file that no longer exists — exactly the deleted/offline entries a
		/// compare with "include non-existing files" keeps in the results. Equality and the
		/// hash code only look at the path, so the key matches the stored entry.
		/// </summary>
		internal static FileEntry CreateLookupKey(string path) => new() { _Path = System.IO.Path.GetFullPath(path) };

		/// <summary>False when no frame and no audio fingerprint was ever read, so the entry cannot match anything.</summary>
		internal bool HasComparableData() => AudioFingerprint != null || grayBytes?.Values.Any(frame => frame != null) == true;

		/// <summary>
		/// A video is compared when at least half of its sampled frames can be read, and two videos match
		/// by the frames both have, which must be as many. So a copy that is cut off or damaged is still found.
		/// </summary>
		internal static int RequiredFrames(int sampledFrames) => Math.Max(1, (sampledFrames + 1) / 2);

		[MemoryPackInclude, MemoryPackOrder(0)]
		internal string _Path;
		[MemoryPackIgnore]
		public string Path {
			get => _Path;
			set {
				FileInfo fileInfo = new(value);
				_Path = fileInfo.FullName;
				Folder = fileInfo.Directory?.FullName ?? string.Empty;
			}
		}
		[MemoryPackOrder(1)]
		public string Folder;
		[MemoryPackOrder(2)]
		public Dictionary<double, byte[]?> grayBytes = new();
		[MemoryPackOrder(3)]
		public MediaInfo? mediaInfo;
		[MemoryPackOrder(4)]
		public EntryFlags Flags;
		[MemoryPackOrder(5)]
		public DateTime DateCreated;
		[MemoryPackOrder(6)]
		public DateTime DateModified;
		[MemoryPackOrder(7)]
		public long FileSize;
		[MemoryPackOrder(8)]
		public Dictionary<double, ulong?> PHashes = new();
		/// <summary>
		/// Aggregated audio fingerprint: one <c>uint</c> per second of audio.
		/// <c>null</c> = not yet extracted; empty array = file has no audio track.
		/// </summary>
		[MemoryPackOrder(9)]
		public uint[]? AudioFingerprint;
		/// <summary>
		/// OpenSubtitles-style content fingerprint (size + head/tail 64 KiB checksum), cached so a
		/// later scan can recognise a MOVED file (same OsHash, old path now gone) and relink it —
		/// reusing its thumbnails/mediaInfo instead of re-decoding. <c>null</c> = not yet computed
		/// (or the file was too small / unreadable when last seen).
		/// </summary>
		[MemoryPackOrder(10)]
		public string? OsHash;
		// Order 11 belonged to the interim inline embeddings schema.
		[MemoryPackInclude, MemoryPackOrder(12), JsonInclude]
		internal VideoSamplingMode SamplingMode;
		// Neural embeddings deliberately do NOT live on FileEntry: at library scale they
		// would permanently bloat the main database and resident memory even for users who
		// never enable AI matching. They are cached in the UnionEmbeddingStore sidecar
		// (VDF.Core.AI), keyed by path and validated by size + mtime.

		[MemoryPackIgnore]
		internal bool invalid = true;

		// Transient compare-phase snapshot, built by ScanEngine.ScanForDuplicates and
		// cleared when the phase ends. compareGray holds the gray-byte arrays aligned
		// with the scan's thumbnail position order (null where the video cannot be read),
		// comparePHashes the pHash of every sampled position (same order, same gaps), and
		// compareIndex the entry's position in the order of the paths. The per-pair hot path reads
		// these instead of probing Dictionary<double,...> with computed keys and hashing
		// the full path string for every candidate pair.
		[MemoryPackIgnore]
		internal byte[]?[]? compareGray {
			get;
			set {
				field = value;
				comparePicture = null;
				compareHasBars = false;
			}
		}
		[MemoryPackIgnore]
		internal ulong?[]? comparePHashes;
		// AI-pass snapshot, aligned like compareGray: the entry's quantized embeddings and,
		// as black-frame guard, whether each position's gray frame has enough non-dark
		// pixels to make its embedding trustworthy (two dark frames embed near-identically).
		[MemoryPackIgnore]
		internal byte[]?[]? compareEmbeddings;
		[MemoryPackIgnore]
		internal bool[]? compareEmbeddingValid;
		[MemoryPackIgnore]
		internal int compareIndex;
		// What compareGray shows inside its black bars, known after FindBars. Nearly every pair only asks
		// whether there are any, so that is kept here.
		[MemoryPackIgnore]
		internal PictureInBars? comparePicture { get; private set; }
		[MemoryPackIgnore]
		internal bool compareHasBars { get; private set; }
		internal void FindBars() {
			comparePicture = new PictureInBars(compareGray!);
			compareHasBars = comparePicture.HasBars;
			compareNextSecond?.FindBars();
		}
		// ForNextFullSecond with its own compareGray and comparePHashes, for comparing this video
		// with those just past that second. Null when there are no such samples.
		[MemoryPackIgnore]
		internal FileEntry? compareNextSecond;

		[MemoryPackIgnore]
		internal bool IsImage {
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get => Flags.Has(EntryFlags.IsImage);
			set => Flags.Set(EntryFlags.IsImage, value);
		}
		[MemoryPackIgnore]
		public bool IsManuallyExcluded {
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get => Flags.Has(EntryFlags.ManuallyExcluded);
			protected set => Flags.Set(EntryFlags.ManuallyExcluded, value);
		}
		[MemoryPackIgnore]
		public bool HasMetadataError {
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get => Flags.Has(EntryFlags.MetadataError);
			protected set => Flags.Set(EntryFlags.MetadataError, value);
		}
		[MemoryPackIgnore]
		public bool HasThubmanilError {
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get => Flags.Has(EntryFlags.ThumbnailError);
			protected set => Flags.Set(EntryFlags.ThumbnailError, value);
		}
		[MemoryPackIgnore]
		public bool IsTooDark {
			[MethodImpl(MethodImplOptions.AggressiveInlining)]
			get => Flags.Has(EntryFlags.TooDark);
			protected set => Flags.Set(EntryFlags.TooDark, value);
		}

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		/// <summary>
		/// Drops everything derived from the file's content so the next scan re-probes and
		/// re-extracts it: media info, gray frames, pHashes, audio fingerprint and every
		/// error/audio flag. Identity data stays (path, dates, size, OsHash, manual
		/// exclusion, reparse-point state) — this is the database editor's "clear cached
		/// hashes" repair action, the lighter alternative to deleting the entry. AI
		/// embeddings live in sidecar caches that self-validate by size + mtime, so they
		/// need no explicit clearing here.
		/// </summary>
		public void ClearCachedMediaData() {
			mediaInfo = null;
			grayBytes.Clear();
			PHashes.Clear();
			AudioFingerprint = null;
			Flags.Set(EntryFlags.ThumbnailError | EntryFlags.SamplingFailed | EntryFlags.MetadataError | EntryFlags.TooDark |
				EntryFlags.NoAudioTrack | EntryFlags.AudioFingerprintError | EntryFlags.SilentAudioTrack, false);
			invalid = true;
		}

		/// <summary>
		/// The file's frames could not be read. Scans skip it from now on, unless FFmpeg only ran out
		/// of time (<paramref name="timedOut"/>): then it sits out this scan and the next one tries
		/// again. Out of time in two scans in a row counts as a failure too, or a file FFmpeg hangs
		/// on would hold up every scan. See <see cref="EntryFlags.SamplingFailed"/>.
		/// </summary>
		internal void MarkSamplingFailed(bool timedOut = false) {
			bool tryAgain = timedOut && !Flags.Any(EntryFlags.SamplingFailed | EntryFlags.ThumbnailError);
			Flags.Set(tryAgain ? EntryFlags.SamplingFailed : EntryFlags.SamplingFailed | EntryFlags.ThumbnailError);
			if (timedOut)
				Logger.Instance.Warn(tryAgain ?
					$"FFmpeg ran out of time on '{Path}'. The file is left out of this scan, the next scan tries it again." :
					$"FFmpeg ran out of time on '{Path}' again. The file is excluded from this and future scans (unless 'Always retry failed sampling' is enabled).");
		}

		internal void ResetVideoSamples(VideoSamplingMode mode) {
			// A checkpoint must serialize the new mode and its samples together.
			lock (this) {
				grayBytes?.Clear();
				PHashes?.Clear();
				Flags.Set(EntryFlags.TooDark, false);
				SamplingMode = mode;
			}
		}

		public double GetGrayBytesIndex(float position) => mediaInfo!.Duration.TotalSeconds * position;
		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public double GetGrayBytesIndex(float position, double? maxSamplingDurationSeconds) {
			double durationSeconds = mediaInfo!.Duration.TotalSeconds;
			if (maxSamplingDurationSeconds.HasValue && maxSamplingDurationSeconds.Value > 0d && durationSeconds > maxSamplingDurationSeconds.Value)
				durationSeconds = maxSamplingDurationSeconds.Value;
			return durationSeconds * position;
		}

		/// <summary>
		/// How close to a full second a video must end to be sampled for that length as well. Most
		/// copies differ by less: a remux by milliseconds, a re-encode by a frame or a bit of audio.
		/// Every further tenth of a second would have another tenth of all videos sampled twice.
		/// </summary>
		internal static readonly TimeSpan NextSecondMargin = TimeSpan.FromSeconds(0.25);

		/// <summary>
		/// This video as if it lasted until its next full second, or null when it ends too far from
		/// it. Copies of 10.98 s and 11.02 s count as 10 s and 11 s, which puts their samples up to a
		/// second apart. The shorter one is therefore sampled for 11 s as well, and compared that way
		/// with the videos that count as 11 s. The result shares this entry's stored samples, but
		/// not its flags: whether it could be sampled says nothing about this video.
		/// </summary>
		internal FileEntry? ForNextFullSecond(double maxSamplingDurationSeconds) {
			if (IsImage || mediaInfo?.ExactDuration is not { } exactDuration)
				return null;
			TimeSpan nextSecond = mediaInfo.Duration + TimeSpan.FromSeconds(1);
			if (nextSecond - exactDuration > NextSecondMargin)
				return null;
			// Sampling stops at the limit for both lengths: the samples would be the same.
			if (maxSamplingDurationSeconds > 0d && mediaInfo.Duration.TotalSeconds >= maxSamplingDurationSeconds)
				return null;
			return new FileEntry {
				_Path = _Path,
				mediaInfo = new MediaInfo { Duration = nextSecond, Streams = mediaInfo.Streams },
				grayBytes = grayBytes,
				PHashes = PHashes,
			};
		}

		public override bool Equals(object? obj) =>
			obj is FileEntry entry &&
			Path.Equals(entry.Path, CoreUtils.IsWindows ?
				StringComparison.OrdinalIgnoreCase :
				StringComparison.Ordinal);

		public override int GetHashCode() => CoreUtils.IsWindows ?
			StringComparer.OrdinalIgnoreCase.GetHashCode(Path) :
			HashCode.Combine(Path);
	}
}
