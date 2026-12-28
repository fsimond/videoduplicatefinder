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
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using VDF.Core.Utils;

namespace VDF.Core.FFTools.FFmpegNative {
	unsafe class VideoStreamDecoder : IDisposable {
		AVCodecContext* _pCodecContext;
		AVFormatContext* _pFormatContext;
		AVFrame* _pFrame;
		AVPacket* _pPacket;
		AVFrame* _pReceivedFrame;
		readonly int _streamIndex;
		readonly AVIOInterruptCB_callback _interruptCbDelegate;
		readonly long _timeoutTicks;
		readonly long _positionTimeoutTicks;
		long _deadlineTicks;
		long _positionDeadlineTicks;
		readonly bool _analysisDecode;
		GCHandle _logLines;
		bool _counted;

		/// <summary>Decoders that are open in this process.</summary>
		static int _openDecoders;
		/// <summary>In a decode worker, which opens one file at a time: how many files all the workers decode at the moment.</summary>
		internal static int FilesInAllWorkers;

		/// <summary>
		/// How many threads a decoder gets: its share of the processor, but only a few for a small
		/// picture, where more of them would mostly wait for each other. The frames are the same with
		/// any number.
		/// </summary>
		internal static int ThreadsFor(int filesAtOnce, int width, int height, int processors) {
			long most = Math.Clamp(4 + (long)width * height / 100_000, 4, 16);
			return (int)Math.Clamp(processors / Math.Max(1, filesAtOnce), 1, most);
		}

		/// <summary>Longest wait for opening the file or for its next packet.</summary>
		internal const int DefaultTimeoutMs = 15_000;
		/// <summary>Longest time one position may take in total; a decode worker's budget allows for it.</summary>
		internal const int DefaultPositionTimeoutMs = 60_000;

		/// <param name="analysisDecode">
		/// True when the frames only feed the tiny comparison outputs (32x32 gray, 224x224 AI
		/// input), never a picture shown to the user. The decoder then skips work that cannot
		/// survive that downscale: the in-loop deblocking filter, the "fast" decoder shortcuts,
		/// and non-reference frames while it decodes forward from the seek keyframe to the
		/// target (the returned frame is then the first reference frame at or after the
		/// target, at most a few frames later). Display thumbnails keep the full decode.
		/// </param>
		public VideoStreamDecoder(string url, AVHWDeviceType HWDeviceType = AVHWDeviceType.AV_HWDEVICE_TYPE_NONE, int timeoutMs = DefaultTimeoutMs, int positionTimeoutMs = DefaultPositionTimeoutMs, bool analysisDecode = false) {
			_analysisDecode = analysisDecode;
			_pFormatContext = ffmpeg.avformat_alloc_context();
			if (_pFormatContext == null)
				throw new FFInvalidExitCodeException("Failed to allocate AVFormatContext.");

			// Set up an interrupt callback so FFmpeg aborts blocking I/O when the
			// timeout expires.  This lets Dispose() run normally and release the
			// file handle — unlike killing a thread, which would leak it.
			// The deadline is re-armed at the start of every TryDecodeFrame: the same
			// decoder serves all sampled positions of a file (batch extraction), and a
			// single construction-time deadline made the TOTAL decode time of the batch
			// count against one 15 s budget — long/slow files tripped the interrupt
			// halfway through and every remaining position failed to CLI fallback.
			// timeoutMs is the longest wait for the next packet; positionTimeoutMs caps one
			// position as a whole, however steadily its packets arrive.
			_timeoutTicks = (long)(timeoutMs / 1000.0 * Stopwatch.Frequency);
			_positionTimeoutTicks = (long)(positionTimeoutMs / 1000.0 * Stopwatch.Frequency);
			_deadlineTicks = Stopwatch.GetTimestamp() + _timeoutTicks;
			_interruptCbDelegate = _ => Stopwatch.GetTimestamp() > _deadlineTicks ? 1 : 0;
			_pFormatContext->interrupt_callback = new AVIOInterruptCB { callback = _interruptCbDelegate };

			_pReceivedFrame = ffmpeg.av_frame_alloc();
			if (_pReceivedFrame == null)
				throw new FFInvalidExitCodeException("Failed to allocate AVFrame for received frame.");
			// avformat_open_input frees the context and nulls the local on failure.
			// Sync the field with the local before checking the result so the finalizer
			// does not later see a dangling pointer if the open fails.
			var pFormatContext = _pFormatContext;
			int openRet = ffmpeg.avformat_open_input(&pFormatContext, url, null, null);
			_pFormatContext = pFormatContext;
			openRet.ThrowExceptionIfError();
			ffmpeg.avformat_find_stream_info(_pFormatContext, null).ThrowExceptionIfError();
			AVCodec* codec = null;

			_streamIndex = ffmpeg.av_find_best_stream(_pFormatContext,
				AVMediaType.AVMEDIA_TYPE_VIDEO, -1, -1, &codec, 0).ThrowExceptionIfError();
			// Skip audio/subtitle/data packets at the demuxer level so slow/network storage
			// doesn't waste I/O reading streams we never decode (mirrors AudioStreamDecoder).
			for (int i = 0; i < (int)_pFormatContext->nb_streams; i++) {
				if (i != _streamIndex)
					_pFormatContext->streams[i]->discard = AVDiscard.AVDISCARD_ALL;
			}
			_pCodecContext = ffmpeg.avcodec_alloc_context3(codec);
			if (_pCodecContext == null)
				throw new FFInvalidExitCodeException("Failed to allocate AVCodecContext.");
			// A reference to the process-wide device, not a new device per file (see HardwareDeviceCache).
			if (HWDeviceType != AVHWDeviceType.AV_HWDEVICE_TYPE_NONE)
				_pCodecContext->hw_device_ctx = HardwareDeviceCache.GetReference(HWDeviceType);
			ffmpeg.avcodec_parameters_to_context(_pCodecContext, _pFormatContext->streams[_streamIndex]->codecpar).ThrowExceptionIfError();
			if (analysisDecode) {
				_pCodecContext->skip_loop_filter = AVDiscard.AVDISCARD_ALL;
				_pCodecContext->flags2 |= ffmpeg.AV_CODEC_FLAG2_FAST;
			}
			// libavcodec uses one thread unless told otherwise. That is enough where the graphics card
			// does the work, and for a still image, which has no further picture to decode.
			if (HWDeviceType == AVHWDeviceType.AV_HWDEVICE_TYPE_NONE && !FileUtils.IsImageFile(url))
				_pCodecContext->thread_count = ThreadsFor(Math.Max(Volatile.Read(ref _openDecoders) + 1, FilesInAllWorkers),
					_pCodecContext->width, _pCodecContext->height, Environment.ProcessorCount);
			_logLines = FfmpegLogCapture.ForDecoder();
			_pCodecContext->opaque = (void*)GCHandle.ToIntPtr(_logLines);
			ffmpeg.avcodec_open2(_pCodecContext, codec, null).ThrowExceptionIfError();

			CodecName = ffmpeg.avcodec_get_name(codec->id);
			AVCodecParameters* codecpar = _pFormatContext->streams[_streamIndex]->codecpar;
			AVPacketSideData* matrixSideData = ffmpeg.av_packet_side_data_get(codecpar->coded_side_data, codecpar->nb_coded_side_data,
				AVPacketSideDataType.AV_PKT_DATA_DISPLAYMATRIX);
			if (matrixSideData != null && matrixSideData->size >= 9 * sizeof(int))
				StreamOrientation = FrameOrientation.FromDisplayMatrix(new ReadOnlySpan<int>(matrixSideData->data, 9));
			// Container-level pixel aspect ratio for anamorphic content; 0/1 when unknown.
			StreamSampleAspectRatio = _pFormatContext->streams[_streamIndex]->sample_aspect_ratio;
			FrameSize = new Size(_pCodecContext->width, _pCodecContext->height);
			if (FrameSize.Width <= 0 || FrameSize.Height <= 0)
				throw new FFInvalidExitCodeException($"Invalid frame dimensions {FrameSize.Width}x{FrameSize.Height}.");
			// For HW decode we intentionally defer the source pixel format until the
			// first frame has been downloaded with av_hwframe_transfer_data — only then
			// do we know the real sw_format (e.g. P010LE for 10-bit HEVC vs NV12 for
			// 8-bit). Guessing before decode breaks 10-bit content.
			PixelFormat = HWDeviceType == AVHWDeviceType.AV_HWDEVICE_TYPE_NONE
				? _pCodecContext->pix_fmt
				: AVPixelFormat.AV_PIX_FMT_NONE;
			IsHardwareDecode = HWDeviceType != AVHWDeviceType.AV_HWDEVICE_TYPE_NONE;

			_pPacket = ffmpeg.av_packet_alloc();
			if (_pPacket == null)
				throw new FFInvalidExitCodeException("Failed to allocate AVPacket.");
			_pFrame = ffmpeg.av_frame_alloc();
			if (_pFrame == null)
				throw new FFInvalidExitCodeException("Failed to allocate AVFrame.");
			_counted = true;
			Interlocked.Increment(ref _openDecoders);
		}

		/// <summary>Threads libavcodec really uses for this file. Some formats can only be decoded by one.</summary>
		internal int ThreadCount => _pCodecContext->thread_count;

		public string CodecName { get; }
		/// <summary>The stream's display matrix, as far as it says how to turn the picture (#910).</summary>
		public FrameOrientation StreamOrientation { get; }

		/// <summary>
		/// How to turn <paramref name="frame"/> upright: its own display matrix when the decoder
		/// attached one (EXIF orientation of a still, a per-frame matrix), else the stream's.
		/// </summary>
		public FrameOrientation GetOrientation(AVFrame frame) {
			AVFrameSideData* sideData = ffmpeg.av_frame_get_side_data(&frame, AVFrameSideDataType.AV_FRAME_DATA_DISPLAYMATRIX);
			if (sideData != null && sideData->size >= 9 * sizeof(int))
				return FrameOrientation.FromDisplayMatrix(new ReadOnlySpan<int>(sideData->data, 9));
			return StreamOrientation;
		}
		public Size FrameSize { get; }
		public AVPixelFormat PixelFormat { get; }
		public bool IsHardwareDecode { get; }
		public AVRational StreamSampleAspectRatio { get; }
		/// <summary>
		/// True when the container carries stream groups (e.g. the HEIF tile grid of an Apple
		/// photo). av_find_best_stream can only pick a single coded stream — for a tiled photo
		/// that is one 512x512 tile or an auxiliary depth/gain-map stream, never the assembled
		/// picture, so callers decoding such images must use the FFmpeg process instead (#869).
		/// </summary>
		public bool HasStreamGroups => _pFormatContext != null && _pFormatContext->nb_stream_groups > 0;

		/// <summary>The container's media info, as ffprobe would report it (see <see cref="NativeMediaInfoReader"/>).</summary>
		public MediaInfo ReadMediaInfo() => NativeMediaInfoReader.Read(_pFormatContext);

		protected virtual void Dispose(bool disposing) {
			ReleaseUnmanaged();
		}

		~VideoStreamDecoder() {
			Dispose(false);
		}

		public void Dispose() {
			Dispose(true);
			GC.SuppressFinalize(this);
		}

		public void ReleaseUnmanaged() {
			// Null each field after freeing so a partially-constructed object's finalizer
			// or a double-Dispose can't pass dangling pointers back to FFmpeg.
			if (_pFrame != null) {
				AVFrame* pFrame = _pFrame;
				ffmpeg.av_frame_free(&pFrame);
				_pFrame = null;
			}
			if (_pReceivedFrame != null) {
				AVFrame* pReceivedFrame = _pReceivedFrame;
				ffmpeg.av_frame_free(&pReceivedFrame);
				_pReceivedFrame = null;
			}
			if (_pPacket != null) {
				AVPacket* pPacket = _pPacket;
				ffmpeg.av_packet_free(&pPacket);
				_pPacket = null;
			}
			if (_pCodecContext != null) {
				AVCodecContext* pCodecContext = _pCodecContext;
				ffmpeg.avcodec_free_context(&pCodecContext);
				_pCodecContext = null;
			}
			// Only now: until then the decoder's threads may still report something.
			if (_logLines.IsAllocated)
				_logLines.Free();
			if (_counted) {
				_counted = false;
				Interlocked.Decrement(ref _openDecoders);
			}
			if (_pFormatContext != null) {
				AVFormatContext* pFormatContext = _pFormatContext;
				ffmpeg.avformat_close_input(&pFormatContext);
				_pFormatContext = null;
			}
		}

		internal enum SendPacketAction { Sent, RetryAfterDrain, SkipCorruptPacket, Error }

		/// <summary>
		/// Classifies an <c>avcodec_send_packet</c> return code so <see cref="TryDecodeFrame"/>
		/// drains buffered frames on <c>EAGAIN</c> and retries the packet instead of throwing.
		/// A decoder with several threads reports a corrupt packet later: when another one is sent, or
		/// in <c>avcodec_receive_frame</c>.
		/// </summary>
		internal static SendPacketAction ClassifySendPacketResult(int sendErr) {
			if (sendErr >= 0)
				return SendPacketAction.Sent;
			if (sendErr == ffmpeg.AVERROR(ffmpeg.EAGAIN))
				return SendPacketAction.RetryAfterDrain;
			if (sendErr == ffmpeg.AVERROR_INVALIDDATA || sendErr == ffmpeg.AVERROR(ffmpeg.EINVAL))
				return SendPacketAction.SkipCorruptPacket;
			return SendPacketAction.Error;
		}

		/// <summary>
		/// Allows another full wait for the next packet, but never past the position's own limit:
		/// with a keyframe minutes before the target, steady reads alone would go on for minutes,
		/// and a scan cannot be stopped inside a decode.
		/// </summary>
		void ResetStallDeadline() =>
			_deadlineTicks = Math.Min(Stopwatch.GetTimestamp() + _timeoutTicks, _positionDeadlineTicks);

		/// <summary>Whether the last position ran into a time limit. The next one would most likely do so too.</summary>
		internal bool RanOutOfTime => Stopwatch.GetTimestamp() > _deadlineTicks;

		public bool TryDecodeFrame(out AVFrame frame, TimeSpan position) {
			// Fresh timeout budget per position — see the constructor note. A retry below shares it.
			_positionDeadlineTicks = Stopwatch.GetTimestamp() + _positionTimeoutTicks;
			if (!_analysisDecode)
				return TryDecodeFrameCore(out frame, position, skipNonReference: false);
			// Rolling forward with non-reference frames skipped can run out of frames when the
			// target sits among trailing non-reference frames at the very end of the stream;
			// retry that position with the full decode before reporting a failure.
			if (TryDecodeFrameCore(out frame, position, skipNonReference: true))
				return true;
			return TryDecodeFrameCore(out frame, position, skipNonReference: false);
		}

		bool TryDecodeFrameCore(out AVFrame frame, TimeSpan position, bool skipNonReference) {
			ResetStallDeadline();
			ffmpeg.av_frame_unref(_pFrame);
			ffmpeg.av_frame_unref(_pReceivedFrame);

			AVStream* stream = _pFormatContext->streams[_streamIndex];
			double ticksPerSecond = (double)stream->time_base.den / stream->time_base.num;
			// Like ffmpeg's input -ss, positions are relative to the start of the file.
			double startPts = _pFormatContext->start_time != ffmpeg.AV_NOPTS_VALUE
				? _pFormatContext->start_time * (ticksPerSecond / ffmpeg.AV_TIME_BASE)
				: stream->start_time != ffmpeg.AV_NOPTS_VALUE ? stream->start_time : 0;
			long targetPts = Convert.ToInt64(startPts + position.TotalSeconds * ticksPerSecond);
			bool seek = position > TimeSpan.Zero;

			// Only seek when a non-zero position is requested. Seeking to the start is at best a
			// no-op and on single-frame image demuxers (image2/mjpeg) it overshoots the lone
			// packet, leaving nothing to decode — which silently broke native still-image decode
			// and forced a CLI fallback for every JPEG (native analogue of the #801 -ss-on-stills
			// bug). For position 0 we just decode forward from the start, matching the CLI grabber.
			if (seek) {
				long seekPts = targetPts;
				// Many formats (MPEG-TS, AVI) seek by decoding time. With B-frames a keyframe is decoded a
				// little before it is shown, so one shown just before the target was missed and the next one
				// returned, seconds later. FFmpeg's own program starts earlier by the same 3/23 s.
				if ((_pFormatContext->iformat->flags & ffmpeg.AVFMT_SEEK_TO_PTS) == 0 && stream->codecpar->video_delay > 0)
					seekPts = Math.Max(Convert.ToInt64(startPts), targetPts - Convert.ToInt64(ticksPerSecond * 3 / 23));
				if (ffmpeg.av_seek_frame(_pFormatContext, _streamIndex, seekPts, ffmpeg.AVSEEK_FLAG_BACKWARD) < 0)
					ffmpeg.av_seek_frame(_pFormatContext, _streamIndex, targetPts, ffmpeg.AVSEEK_FLAG_ANY).ThrowExceptionIfError();

				ffmpeg.avcodec_flush_buffers(_pCodecContext);
			}
			// Only after a real seek: position 0 (and still images) decode the first frame anyway.
			_pCodecContext->skip_frame = skipNonReference && seek ? AVDiscard.AVDISCARD_NONREF : AVDiscard.AVDISCARD_DEFAULT;

			// Decode forward from keyframe until we reach the target PTS.
			// Cap iterations to prevent infinite loops on corrupt files.
			const int maxIterations = 10_000;
			// AVERROR_INVALIDDATA on the first read(s) after seek is normal: the demuxer
			// can hand us partial packets between the seek target and the next keyframe.
			// Skip them silently rather than tearing down the decoder and falling back
			// to the CLI process — see issue #731. Cap so a truly corrupt file still bails.
			const int maxBadPackets = 64;
			int badPacketCount = 0;
			bool IsBadPacket(int error) => error < 0 && ClassifySendPacketResult(error) == SendPacketAction.SkipCorruptPacket;
			// Once the demuxer is exhausted we send a single null packet to put the decoder
			// into draining mode. Intra single-frame codecs (e.g. MJPEG still images) buffer
			// their only frame and emit it only after a flush; without draining that frame is
			// never received and still-image decoding fails outright, forcing a CLI fallback
			// (native analogue of the #801 -ss-on-stills bug).
			bool draining = false;
			bool hasPendingPacket = false;
			bool foundFrame = false;
			try {
				for (int iter = 0; iter < maxIterations; iter++) {
					// The interrupt callback only runs when FFmpeg reads from the file. Packets
					// it has already buffered can keep the decoder busy without a single read.
					if (Stopwatch.GetTimestamp() > _positionDeadlineTicks)
						ffmpeg.AVERROR_EXIT.ThrowExceptionIfError();
					if (!draining) {
						if (!hasPendingPacket) {
							int error;
							while (true) {
								ffmpeg.av_packet_unref(_pPacket);
								error = ffmpeg.av_read_frame(_pFormatContext, _pPacket);
								if (error == ffmpeg.AVERROR_EOF) {
									// No more packets — flush the decoder rather than giving up.
									ffmpeg.av_packet_unref(_pPacket);
									int flushErr = ffmpeg.avcodec_send_packet(_pCodecContext, null);
									if (flushErr == ffmpeg.AVERROR(ffmpeg.EAGAIN)) {
										// Decoder output buffer is full; drain a frame first before flushing.
										break;
									}
									flushErr.ThrowExceptionIfError();
									draining = true;
									break;
								}
								if (error == ffmpeg.AVERROR_INVALIDDATA) {
									if (++badPacketCount > maxBadPackets) {
										frame = *_pFrame;
										return false;
									}
									continue;
								}
								error.ThrowExceptionIfError();
								// Reset the stall deadline whenever forward packet I/O succeeds, so slow
								// network shares making steady progress don't trip the timeout (#793).
								ResetStallDeadline();
								if (_pPacket->stream_index == _streamIndex) {
									hasPendingPacket = true;
									break;
								}
							}
						}

						if (hasPendingPacket) {
							int sendErr = ffmpeg.avcodec_send_packet(_pCodecContext, _pPacket);
							switch (ClassifySendPacketResult(sendErr)) {
								case SendPacketAction.RetryAfterDrain:
									// Decoder input queue is full; keep _pPacket intact, drain via
									// avcodec_receive_frame below, and retry sending it next iteration.
									break;
								case SendPacketAction.SkipCorruptPacket:
									ffmpeg.av_packet_unref(_pPacket);
									hasPendingPacket = false;
									if (++badPacketCount > maxBadPackets) {
										frame = *_pFrame;
										return false;
									}
									continue;
								case SendPacketAction.Error:
									ffmpeg.av_packet_unref(_pPacket);
									hasPendingPacket = false;
									sendErr.ThrowExceptionIfError();
									break;
								default:
									ffmpeg.av_packet_unref(_pPacket);
									hasPendingPacket = false;
									break;
							}
						}
					}

					int recvErr = ffmpeg.avcodec_receive_frame(_pCodecContext, _pFrame);
					if (recvErr == ffmpeg.AVERROR(ffmpeg.EAGAIN)) {
						// In draining mode EAGAIN cannot occur; if it somehow does, the decoder
						// has nothing left to give, so bail rather than spin to maxIterations.
						if (draining) {
							frame = *_pFrame;
							return false;
						}
						continue;
					}
					if (IsBadPacket(recvErr) && ++badPacketCount <= maxBadPackets)
						continue;
					if (recvErr < 0) { // includes AVERROR_EOF: decoder fully drained, no frame at target
						frame = *_pFrame;
						return false;
					}

					// Check if we've reached or passed the target position. Containers without
					// presentation timestamps (AVI, some WMV) leave pts unset on many frames,
					// keyframes included; stopping at those returned the keyframe's picture,
					// seconds early. FFmpeg's best-effort timestamp fills them in from the packet
					// timing, as the FFmpeg CLI does when it seeks.
					long framePts = _pFrame->best_effort_timestamp;
					if (framePts >= targetPts || framePts == ffmpeg.AV_NOPTS_VALUE) {
						foundFrame = true;
						break;
					}

					// Not at target yet - discard this frame and decode the next
					ffmpeg.av_frame_unref(_pFrame);
				}
			}
			finally {
				ffmpeg.av_packet_unref(_pPacket);
			}

			if (!foundFrame) {
				frame = *_pFrame;
				return false;
			}

			// Only download when the frame actually lives in GPU memory. Hardware
			// decoders can silently fall back to software frames (unsupported
			// profile/level); calling av_hwframe_transfer_data on those returns
			// EINVAL and needlessly failed the whole file to the CLI fallback.
			// Callers already read the source format from the frame itself when
			// hardware decode was requested, so a software frame flows through fine.
			if (_pCodecContext->hw_device_ctx != null && _pFrame->hw_frames_ctx != null) {
				ffmpeg.av_hwframe_transfer_data(_pReceivedFrame, _pFrame, 0).ThrowExceptionIfError();
				// The transfer copies only pixel data; frame properties live on the source
				// hw frame and must be carried across explicitly. Notably sample_aspect_ratio,
				// which the display-thumbnail path reads to widen anamorphic content — without
				// this the SAR correction silently no-ops under hardware decode.
				ffmpeg.av_frame_copy_props(_pReceivedFrame, _pFrame);
				frame = *_pReceivedFrame;
			}
			else
				frame = *_pFrame;

			return true;
		}

	}
}
