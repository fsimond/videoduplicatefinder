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

using System;
using MemoryPack;
using VDF.Core.Utils;

namespace VDF.Core {

#pragma warning disable CS8618 // Non-nullable field is uninitialized.
	[MemoryPackable(GenerateType.VersionTolerant)]
	public sealed partial class MediaInfo {
		[MemoryPackOrder(0)]
		public StreamInfo[] Streams { get; set; }

		/// <summary>
		/// The length in whole seconds: what is shown, sorted by and tested for equality, and what
		/// the sample positions are a share of. Copies often differ by a few hundredths; cut to
		/// whole seconds they are sampled at the same moments.
		/// </summary>
		[MemoryPackOrder(1)]
		public TimeSpan Duration { get; set; }

		/// <summary>
		/// The length as the container states it: zero when it states none, null for entries probed
		/// before this was kept (the next scan probes those once more). It tells which videos end
		/// just before a full second, see <see cref="FileEntry.ForNextFullSecond"/>.
		/// </summary>
		[MemoryPackOrder(2)]
		public TimeSpan? ExactDuration { get; set; }

		/// <summary>
		/// Sets both lengths from the seconds FFmpeg reports. It counts in microseconds; rounding
		/// to those gives the native reader and the ffprobe reader the same value to the tick.
		/// </summary>
		internal void SetDuration(double seconds) {
			TimeSpan exact = TimeSpan.FromMicroseconds(Math.Round(seconds * 1_000_000d));
			ExactDuration = exact;
			Duration = exact.TrimMiliseconds();
		}

		[MemoryPackable(GenerateType.VersionTolerant)]
		public partial class StreamInfo {

			[MemoryPackOrder(0)]
			public string Index { get; set; }

			[MemoryPackOrder(1)]
			public string CodecName { get; set; }

			[MemoryPackOrder(2)]
			public string CodecLongName { get; set; }

			[MemoryPackOrder(3)]
			public string CodecType { get; set; }

			[MemoryPackOrder(4)]
			public string PixelFormat { get; set; }

			[MemoryPackOrder(5)]
			public int Width { get; set; }

			[MemoryPackOrder(6)]
			public int Height { get; set; }

			[MemoryPackOrder(7)]
			public int SampleRate { get; set; }

			[MemoryPackOrder(8)]
			public string ChannelLayout { get; set; }

			[MemoryPackOrder(9)]
			public long BitRate { get; set; }

			[MemoryPackOrder(10)]
			public float FrameRate { get; set; }

			[MemoryPackOrder(11)]
			public int Channels { get; set; }
			[MemoryPackOrder(12)]
			public string HdrFormat { get; set; }
			/// <summary>
			/// Embedded cover art or thumbnail (disposition attached_pic): a video stream of
			/// one still picture, never the video itself (#905). False for entries probed
			/// before this existed; <see cref="ViewModels.DuplicateItem.SelectVideoStream"/>
			/// recognizes most of those by their codec.
			/// </summary>
			[MemoryPackOrder(13)]
			public bool IsAttachedPicture { get; set; }
			/// <summary>
			/// The stream's language tag as the container stores it ("ger", "eng"), empty when
			/// the stream has none or says "und" (#899). Null for entries probed before this
			/// existed; <see cref="ScanEngine.BackfillTrackLanguages"/> fills those in for the
			/// files that end up in the results.
			/// </summary>
			[MemoryPackOrder(14)]
			public string? Language { get; set; }
		}
	}
#pragma warning restore CS8618 // Non-nullable field is uninitialized.
}
