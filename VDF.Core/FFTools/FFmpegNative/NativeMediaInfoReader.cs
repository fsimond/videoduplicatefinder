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
using FFmpeg.AutoGen;
using VDF.Core.Utils;

namespace VDF.Core.FFTools.FFmpegNative {
	/// <summary>
	/// Builds the <see cref="MediaInfo"/> that <see cref="FFProbeJsonReader"/> reads from
	/// <c>ffprobe -show_format -show_streams</c>, straight from an <see cref="AVFormatContext"/>
	/// that has already been through <c>avformat_find_stream_info</c>. ffprobe prints these same
	/// libavformat/libavcodec fields, so the native scan can take the media info from the
	/// decoder it opens anyway instead of starting an ffprobe process that opens and analyses
	/// the file a second time.
	/// </summary>
	internal static unsafe class NativeMediaInfoReader {
		internal static MediaInfo Read(AVFormatContext* format) {
			var info = new MediaInfo {
				Streams = new MediaInfo.StreamInfo[format->nb_streams],
				ExactDuration = TimeSpan.Zero, // probed; stays zero when the container states no length
			};
			// ffprobe prints the format duration only when it is known. Both readers set it the
			// same way, so sample positions match the ffprobe path.
			if (format->duration != ffmpeg.AV_NOPTS_VALUE && format->duration >= 0)
				info.SetDuration(format->duration / (double)ffmpeg.AV_TIME_BASE);

			bool foundBitRate = false;
			for (int i = 0; i < format->nb_streams; i++) {
				AVStream* stream = format->streams[i];
				AVCodecParameters* par = stream->codecpar;
				// HdrFormat is "" on non-video streams, as the JSON reader computes it for every stream.
				var s = new MediaInfo.StreamInfo { Index = stream->index.ToString(), HdrFormat = string.Empty };
				info.Streams[i] = s;

				AVCodecDescriptor* descriptor = ffmpeg.avcodec_descriptor_get(par->codec_id);
				if (descriptor != null) {
					s.CodecName = Marshal.PtrToStringUTF8((IntPtr)descriptor->name)!;
					if (descriptor->long_name != null)
						s.CodecLongName = Marshal.PtrToStringUTF8((IntPtr)descriptor->long_name)!;
				}
				string? mediaType = ffmpeg.av_get_media_type_string(par->codec_type);
				if (mediaType != null)
					s.CodecType = mediaType;
				if (par->bit_rate > 0) {
					s.BitRate = par->bit_rate;
					foundBitRate = true;
				}
				s.IsAttachedPicture = (stream->disposition & ffmpeg.AV_DISPOSITION_ATTACHED_PIC) != 0;
				// ffprobe prints r_frame_rate for every stream ("0/0" for audio), which the JSON
				// reader maps to -1 when a term is zero.
				AVRational rate = stream->r_frame_rate;
				s.FrameRate = rate.num > 0 && rate.den > 0 ? rate.num / (float)rate.den : -1f;
				AVDictionaryEntry* language = ffmpeg.av_dict_get(stream->metadata, "language", null, 0);
				s.Language = language != null
					? FFProbeJsonReader.NormalizeLanguageTag(Marshal.PtrToStringUTF8((IntPtr)language->value) ?? string.Empty)
					: string.Empty;

				switch (par->codec_type) {
				case AVMediaType.AVMEDIA_TYPE_VIDEO:
					s.Width = par->width;
					s.Height = par->height;
					if (par->format >= 0) {
						string? pixelFormat = ffmpeg.av_get_pix_fmt_name((AVPixelFormat)par->format);
						if (pixelFormat != null)
							s.PixelFormat = pixelFormat;
					}
					s.HdrFormat = FFProbeJsonReader.ComputeHdrFormat(
						ffmpeg.av_color_transfer_name(par->color_trc), SideDataTypes(par));
					break;
				case AVMediaType.AVMEDIA_TYPE_SUBTITLE:
					// Bitmap subtitles carry a size; ffprobe prints it when known.
					s.Width = par->width;
					s.Height = par->height;
					break;
				case AVMediaType.AVMEDIA_TYPE_AUDIO:
					s.SampleRate = par->sample_rate;
					s.Channels = par->ch_layout.nb_channels;
					if (par->ch_layout.order != AVChannelOrder.AV_CHANNEL_ORDER_UNSPEC) {
						const int size = 128;
						byte* buffer = stackalloc byte[size];
						if (ffmpeg.av_channel_layout_describe(&par->ch_layout, buffer, size) > 0)
							s.ChannelLayout = Marshal.PtrToStringUTF8((IntPtr)buffer) ?? string.Empty;
					}
					break;
				}
			}

			// The container bit rate fallback, exactly as FFProbeJsonReader applies it (#940).
			if (info.Streams.Length > 0 && format->bit_rate > 0)
				FFProbeJsonReader.ApplyFormatBitRateFallback(info, format->bit_rate, foundBitRate);
			return info;
		}

		/// <summary>The stream side data type names, joined like ffprobe's side_data_list.</summary>
		static string? SideDataTypes(AVCodecParameters* par) {
			if (par->nb_coded_side_data <= 0 || par->coded_side_data == null)
				return null;
			var names = new List<string>(par->nb_coded_side_data);
			for (int i = 0; i < par->nb_coded_side_data; i++) {
				string? name = ffmpeg.av_packet_side_data_name(par->coded_side_data[i].type);
				if (name != null)
					names.Add(name);
			}
			return names.Count > 0 ? string.Join("|", names) : null;
		}
	}
}
