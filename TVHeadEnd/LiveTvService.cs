using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using TVHeadEnd.DataHelper;
using TVHeadEnd.Helper;
using TVHeadEnd.HTSP;
using TVHeadEnd.HTSP.Responses;
using static TVHeadEnd.TicketType;

namespace TVHeadEnd
{
    public class LiveTvService : ILiveTvService
    {
        /// <summary>
        /// DVR_AUTOREC_BTYPE_ALL - record any broadcast.
        /// </summary>
        private const int BroadcastTypeAll = 0;

        /// <summary>
        /// DVR_AUTOREC_BTYPE_NEW_OR_UNKNOWN - record only broadcasts flagged as new or unflagged.
        /// </summary>
        private const int BroadcastTypeNewOrUnknown = 1;

        private readonly IMediaEncoder _mediaEncoder;
        private readonly VideoProbeCache _videoCache;

        private readonly TimeSpan _timeout = TimeSpan.FromMinutes(5);

        private readonly HTSConnectionHandler _htsConnectionHandler;
        private readonly AccessTicketHandler _channelTicketHandler;

        private readonly ILogger<LiveTvService> _logger;
        private volatile IReadOnlyDictionary<string, string> _channelIcons = new Dictionary<string, string>();

        public LiveTvService(ILoggerFactory loggerFactory, IMediaEncoder mediaEncoder, HTSConnectionHandler connectionHandler, IMemoryCache videoCache)
        {
            // System.Diagnostics.StackTrace t = new System.Diagnostics.StackTrace();
            _logger = loggerFactory.CreateLogger<LiveTvService>();
            _logger.LogDebug("LiveTvService()");

            _htsConnectionHandler = connectionHandler;
            _htsConnectionHandler.SetLiveTvService(this);
            {
                var lifeSpan = TimeSpan.FromSeconds(15);       // Revalidate tickets every 15 seconds
                var requestTimeout = TimeSpan.FromSeconds(10); // First request retry after 10 seconds
                var retries = 2;                               // Number of times to retry getting tickets
                _channelTicketHandler = new AccessTicketHandler(loggerFactory, _htsConnectionHandler.RequestAsync, requestTimeout, retries, lifeSpan, Channel);
            }

            // Added for stream probing
            _mediaEncoder = mediaEncoder;
            _videoCache = new VideoProbeCache(videoCache);
        }

        public DateTime LastRecordingChange { get; private set; } = DateTime.MinValue;

        public string HomePageUrl
        {
            get { return "http://tvheadend.org/"; }
        }

        public string Name
        {
            get { return "TVHclient LiveTvService"; }
        }

        public async Task CancelSeriesTimerAsync(string timerId, CancellationToken cancellationToken)
        {
            int timeOut = await WaitForInitialLoadTask(cancellationToken).ConfigureAwait(false);
            if (timeOut == -1 || cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug("LiveTvService.CancelSeriesTimerAsync: call cancelled or timed out");
                return;
            }

            HTSMessage deleteAutorecMessage = new HTSMessage();
            deleteAutorecMessage.Method = "deleteAutorecEntry";
            deleteAutorecMessage.PutField("id", timerId);

            var twtRes = await _htsConnectionHandler.RequestAsync(deleteAutorecMessage, _timeout, cancellationToken).ConfigureAwait(false);
            LastRecordingChange = DateTime.UtcNow;

            if (twtRes.HasTimeout)
            {
                _logger.LogError("LiveTvService.CancelSeriesTimerAsync: can't delete recording because the timeout was reached");
            }
            else
            {
                HTSMessage deleteAutorecResponse = twtRes.Result;
                bool success = deleteAutorecResponse.GetInt("success", 0) == 1;
                if (!success)
                {
                    if (deleteAutorecResponse.ContainsField("error"))
                    {
                        _logger.LogError("LiveTvService.CancelSeriesTimerAsync: can't delete recording: '{Why}'", deleteAutorecResponse.GetString("error"));
                    }
                    else if (deleteAutorecResponse.ContainsField("noaccess"))
                    {
                        _logger.LogError("LiveTvService.CancelSeriesTimerAsync: can't delete recording: '{Why}'", deleteAutorecResponse.GetString("noaccess"));
                    }
                }
            }
        }

        public async Task CancelTimerAsync(string timerId, CancellationToken cancellationToken)
        {
            int timeOut = await WaitForInitialLoadTask(cancellationToken).ConfigureAwait(false);
            if (timeOut == -1 || cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug("LiveTvService.CancelTimerAsync: call cancelled or timed out");
                return;
            }

            HTSMessage cancelTimerMessage = new HTSMessage();
            cancelTimerMessage.Method = "cancelDvrEntry";
            cancelTimerMessage.PutField("id", timerId);

            var twtRes = await _htsConnectionHandler.RequestAsync(cancelTimerMessage, _timeout, cancellationToken).ConfigureAwait(false);
            LastRecordingChange = DateTime.UtcNow;

            if (twtRes.HasTimeout)
            {
                _logger.LogError("LiveTvService.CancelTimerAsync: can't cancel timer because the timeout was reached");
            }
            else
            {
                HTSMessage cancelTimerResponse = twtRes.Result;
                bool success = cancelTimerResponse.GetInt("success", 0) == 1;
                if (!success)
                {
                    if (cancelTimerResponse.ContainsField("error"))
                    {
                        _logger.LogError("LiveTvService.CancelTimerAsync: can't cancel timer: '{Why}'", cancelTimerResponse.GetString("error"));
                    }
                    else if (cancelTimerResponse.ContainsField("noaccess"))
                    {
                        _logger.LogError("LiveTvService.CancelTimerAsync: can't cancel timer: '{Why}'", cancelTimerResponse.GetString("noaccess"));
                    }
                }
            }
        }

        public Task CloseLiveStream(string id, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _logger.LogDebug("Closed stream for subscription {Id}", id);
            return Task.CompletedTask;
        }

        public async Task CreateSeriesTimerAsync(SeriesTimerInfo info, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(info);

            int timeOut = await WaitForInitialLoadTask(cancellationToken).ConfigureAwait(false);
            if (timeOut == -1 || cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug("LiveTvService.CreateSeriesTimerAsync: call cancelled or timed out");
                return;
            }

            HTSMessage createAutorecMessage = new HTSMessage();
            createAutorecMessage.Method = "addAutorecEntry";
            BuildAutorecFields(createAutorecMessage, info);
            createAutorecMessage.PutField("configName", _htsConnectionHandler.GetProfile());

            await SendAutorecMessage(createAutorecMessage, nameof(CreateSeriesTimerAsync), cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Fills in the autorec fields shared by addAutorecEntry and updateAutorecEntry.
        /// </summary>
        /// <param name="message">The message to populate.</param>
        /// <param name="info">The series timer to translate.</param>
        private void BuildAutorecFields(HTSMessage message, SeriesTimerInfo info)
        {
            message.PutField("title", info.Name);

            // A negative channelId means "any channel" from HTSP v25 on; older servers treat an
            // absent channelId the same way, so it is only sent for a channel-bound timer.
            if (!info.RecordAnyChannel && !string.IsNullOrEmpty(info.ChannelId))
            {
                message.PutField("channelId", Convert.ToInt32(info.ChannelId, CultureInfo.InvariantCulture));
            }
            else if (_htsConnectionHandler.GetNegotiatedProtocolVersion() > 24)
            {
                message.PutField("channelId", -1);
            }

            if (info.Days != null && info.Days.Count > 0 && info.Days.Count < 7)
            {
                message.PutField("daysOfWeek", AutorecDataHelper.GetDaysOfWeekFromList(info.Days));
            }

            // "start"/"startWindow" are minutes from midnight, -1 meaning any time.
            if (info.RecordAnyTime)
            {
                message.PutField("start", -1);
                message.PutField("startWindow", -1);
            }
            else
            {
                int start = AutorecDataHelper.GetMinutesFromMidnight(info.StartDate);
                message.PutField("start", start);
                message.PutField("startWindow", (start + 30) % (24 * 60));
            }

            // Padding is exchanged in minutes; 0 falls back to the DVR configuration.
            message.PutField("startExtra", (long)(info.PrePaddingSeconds / 60));
            message.PutField("stopExtra", (long)(info.PostPaddingSeconds / 60));
            message.PutField("priority", _htsConnectionHandler.GetPriority());
            message.PutField("broadcastType", info.RecordNewOnly ? BroadcastTypeNewOrUnknown : BroadcastTypeAll);
        }

        /// <summary>
        /// Sends an autorec message and logs whatever TVHeadend reports back.
        /// </summary>
        /// <param name="message">The autorec message to send.</param>
        /// <param name="caller">The calling method, used for log context.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task representing the operation.</returns>
        private async Task SendAutorecMessage(HTSMessage message, string caller, CancellationToken cancellationToken)
        {
            var twtRes = await _htsConnectionHandler.RequestAsync(message, _timeout, cancellationToken).ConfigureAwait(false);
            LastRecordingChange = DateTime.UtcNow;

            if (twtRes.HasTimeout)
            {
                _logger.LogError("LiveTvService.{Caller}: can't change series timer because the timeout was reached", caller);
                return;
            }

            HTSMessage response = twtRes.Result;
            if (response.GetInt("success", 0) == 1)
            {
                return;
            }

            if (response.ContainsField("error"))
            {
                _logger.LogError("LiveTvService.{Caller}: can't change series timer: '{Why}'", caller, response.GetString("error"));
            }
            else if (response.ContainsField("noaccess"))
            {
                _logger.LogError("LiveTvService.{Caller}: can't change series timer: user is not allowed to record", caller);
            }
        }

        public async Task CreateTimerAsync(TimerInfo info, CancellationToken cancellationToken)
        {
            int timeOut = await WaitForInitialLoadTask(cancellationToken).ConfigureAwait(false);
            if (timeOut == -1 || cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug("LiveTvService.CreateTimerAsync: call cancelled or timed out");
                return;
            }

            HTSMessage createTimerMessage = new HTSMessage();
            createTimerMessage.Method = "addDvrEntry";
            createTimerMessage.PutField("channelId", info.ChannelId);
            createTimerMessage.PutField("start", DateTimeHelper.GetUnixUtcTimeFromUtcDateTime(info.StartDate));
            createTimerMessage.PutField("stop", DateTimeHelper.GetUnixUtcTimeFromUtcDateTime(info.EndDate));
            createTimerMessage.PutField("startExtra", (long)(info.PrePaddingSeconds / 60));
            createTimerMessage.PutField("stopExtra", (long)(info.PostPaddingSeconds / 60));
            createTimerMessage.PutField("priority", _htsConnectionHandler.GetPriority()); // info.Priority delivers always 0 - no GUI
            createTimerMessage.PutField("configName", _htsConnectionHandler.GetProfile());
            createTimerMessage.PutField("description", info.Overview);
            createTimerMessage.PutField("title", info.Name);
            createTimerMessage.PutField("creator", Plugin.Instance.Configuration.Username);

            var twtRes = await _htsConnectionHandler.RequestAsync(createTimerMessage, _timeout, cancellationToken).ConfigureAwait(false);
            LastRecordingChange = DateTime.UtcNow;

            if (twtRes.HasTimeout)
            {
                _logger.LogError("LiveTvService.CreateTimerAsync: can't create timer because the timeout was reached");
            }
            else
            {
                HTSMessage createTimerResponse = twtRes.Result;
                bool success = createTimerResponse.GetInt("success", 0) == 1;
                if (!success)
                {
                    if (createTimerResponse.ContainsField("error"))
                    {
                        _logger.LogError("LiveTvService.CreateTimerAsync: can't create timer: '{Why}'", createTimerResponse.GetString("error"));
                    }
                    else if (createTimerResponse.ContainsField("noaccess"))
                    {
                        _logger.LogError("LiveTvService.CreateTimerAsync: can't create timer: '{Why}'", createTimerResponse.GetString("noaccess"));
                    }
                }
            }
        }

        public async Task DeleteRecordingAsync(string recordingId, CancellationToken cancellationToken)
        {
            int timeOut = await WaitForInitialLoadTask(cancellationToken).ConfigureAwait(false);
            if (timeOut == -1 || cancellationToken.IsCancellationRequested)
            {
                _logger.LogError("LiveTvService.DeleteRecordingAsync: call cancelled or timed out");
                return;
            }

            HTSMessage deleteRecordingMessage = new HTSMessage();
            deleteRecordingMessage.Method = "deleteDvrEntry";
            deleteRecordingMessage.PutField("id", recordingId);

            var twtRes = await _htsConnectionHandler.RequestAsync(deleteRecordingMessage, _timeout, cancellationToken).ConfigureAwait(false);
            LastRecordingChange = DateTime.UtcNow;

            if (twtRes.HasTimeout)
            {
                _logger.LogError("LiveTvService.DeleteRecordingAsync: can't delete recording because the timeout was reached");
            }
            else
            {
                HTSMessage deleteRecordingResponse = twtRes.Result;
                bool success = deleteRecordingResponse.GetInt("success", 0) == 1;
                if (!success)
                {
                    if (deleteRecordingResponse.ContainsField("error"))
                    {
                        _logger.LogError("LiveTvService.DeleteRecordingAsync: can't delete recording: '{Why}'", deleteRecordingResponse.GetString("error"));
                    }
                    else if (deleteRecordingResponse.ContainsField("noaccess"))
                    {
                        _logger.LogError("LiveTvService.DeleteRecordingAsync: can't delete recording: '{Why}'", deleteRecordingResponse.GetString("noaccess"));
                    }
                }
            }
        }

        public async Task<IEnumerable<ChannelInfo>> GetChannelsAsync(CancellationToken cancellationToken)
        {
            int timeOut = await WaitForInitialLoadTask(cancellationToken).ConfigureAwait(false);
            if (timeOut == -1 || cancellationToken.IsCancellationRequested)
            {
                _logger.LogError("LiveTvService.GetChannelsAsync: call cancelled or timed out - returning empty list");
                return new List<ChannelInfo>();
            }

            var channels = _htsConnectionHandler.BuildChannelInfos(cancellationToken);
            await _htsConnectionHandler.PopulateChannelIconsAsync(channels, cancellationToken).ConfigureAwait(false);
            // Publish one complete snapshot so parallel guide queries can share local files.
            _channelIcons = channels
                .Where(channel => !string.IsNullOrEmpty(channel.ImagePath))
                .ToDictionary(channel => channel.Id, channel => channel.ImagePath!, StringComparer.Ordinal);
            return channels;
        }

        public async Task<MediaSourceInfo> GetChannelStream(string channelId, string streamId, CancellationToken cancellationToken)
        {
            bool fast = Plugin.Instance.Configuration.FastChannelSwitching;
            bool multiTrack = _htsConnectionHandler.GetEnableSubsMaudios();
            bool copy = Plugin.Instance.Configuration.EnableVideoCopy && !_htsConnectionHandler.GetForceDeinterlace();
            var video = copy && !multiTrack ? await _videoCache.GetAsync(channelId, DetectVideoAsync, cancellationToken).ConfigureAwait(false) : null;

            if (multiTrack)
            {
                _logger.LogInformation("LiveTvService.GetChannelStream: support for live TV subtitles and multiple audio tracks is enabled");

                MediaSourceInfo livetvasset = new MediaSourceInfo();

                livetvasset.Id = channelId;

                livetvasset.Protocol = MediaProtocol.Http;
                ConfigureSwitching(livetvasset, fast, _htsConnectionHandler.GetForceDeinterlace());
                livetvasset.RequiresClosing = true;
                livetvasset.SupportsProbing = false;
                livetvasset.Container = "mpegts";
                livetvasset.RequiresOpening = true;
                livetvasset.IsInfiniteStream = true;

                // Probe the asset stream to determine available sub-streams
                try
                {
                    await ProbeStream(livetvasset, channelId, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (fast && ex is not OperationCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning("Short live TV probe failed ({Error}). Retrying with standard analysis", ex.GetType().Name);
                    ConfigureSwitching(livetvasset, false, false);
                    await ProbeStream(livetvasset, channelId, cancellationToken).ConfigureAwait(false);
                }

                // If enabled, force video deinterlacing for channels
                if (_htsConnectionHandler.GetForceDeinterlace())
                {
                    livetvasset.SupportsDirectStream = false;

                    _logger.LogInformation("LiveTvService.GetChannelStream: force video deinterlacing for all channels and recordings is enabled");

                    foreach (MediaStream i in livetvasset.MediaStreams)
                    {
                        if (i.Type == MediaStreamType.Video)
                        {
                            i.IsInterlaced = true;
                        }
                    }
                }

                var playbackTicket = await _channelTicketHandler.GetTicket(channelId, cancellationToken).ConfigureAwait(false);
                livetvasset.Path = _htsConnectionHandler.GetPlaybackUrl(playbackTicket);
                return livetvasset;
            }
            else
            {
                var ticket = await _channelTicketHandler.GetTicket(channelId, cancellationToken).ConfigureAwait(false);
                var source = new MediaSourceInfo
                {
                    Id = channelId,
                    Path = _htsConnectionHandler.GetPlaybackUrl(ticket),
                    Protocol = MediaProtocol.Http,
                    SupportsProbing = false,
                    Container = "mpegts",
                    MediaStreams = new List<MediaStream>
                    {
                        new MediaStream
                        {
                            Type = MediaStreamType.Video,
                            // Set the index to -1 because we don't know the exact index of the video stream within the container
                            Index = -1,
                            // Set to true if unknown to enable deinterlacing
                            IsInterlaced = true,
                            RealFrameRate = 50.0F
                        },
                        new MediaStream
                        {
                            Type = MediaStreamType.Audio,
                            // Set the index to -1 because we don't know the exact index of the audio stream within the container
                            Index = -1
                        }
                    }
                };
                ConfigureSwitching(source, fast, _htsConnectionHandler.GetForceDeinterlace());
                if (video != null)
                {
                    ApplyVideoFormat(source, video);
                }

                return source;
            }
        }

        private async Task<MediaStream?> DetectVideoAsync(string channelId, CancellationToken cancellationToken)
        {
            try
            {
                var ticket = await _channelTicketHandler.GetProbeTicket(channelId, cancellationToken).ConfigureAwait(false);
                var request = new MediaInfoRequest
                {
                    MediaType = MediaBrowser.Model.Dlna.DlnaProfileType.Video,
                    MediaSource = new MediaSourceInfo
                    {
                        Id = channelId,
                        Path = _htsConnectionHandler.GetPlaybackUrl(ticket),
                        Protocol = MediaProtocol.Http,
                        Container = "mpegts",
                        AnalyzeDurationMs = 1000,
                        IsInfiniteStream = true
                    },
                    ExtractChapters = false
                };
                var info = await _mediaEncoder.GetMediaInfo(request, cancellationToken).ConfigureAwait(false);
                return info?.MediaStreams.FirstOrDefault(stream => stream.Type == MediaStreamType.Video);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Video format check for channel {Channel} failed ({Error}). Using normal playback", channelId, ex.GetType().Name);
                return null;
            }
        }

        internal static void ApplyVideoFormat(MediaSourceInfo source, MediaStream video)
        {
            if (!string.Equals(video.Codec, "h264", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            // Preserve interlace and profile restrictions. Jellyfin decides whether the client can copy.
            var target = source.MediaStreams.First(stream => stream.Type == MediaStreamType.Video);
            target.Codec = video.Codec;
            target.Profile = video.Profile;
            target.Level = video.Level;
            target.Width = video.Width;
            target.Height = video.Height;
            target.BitDepth = video.BitDepth;
            target.PixelFormat = video.PixelFormat;
            target.BitRate = video.BitRate;
            target.RealFrameRate = video.RealFrameRate;
            target.AverageFrameRate = video.AverageFrameRate;
            target.IsInterlaced = video.IsInterlaced;
            target.IsAVC = video.IsAVC;
            target.IsAnamorphic = video.IsAnamorphic;

            // Register a live stream so Jellyfin can copy broadcasts with no declared bitrate.
            source.RequiresOpening = true;
            source.RequiresClosing = true;
            source.IsInfiniteStream = true;
            source.SupportsDirectStream = true;
        }

        internal static void ConfigureSwitching(MediaSourceInfo source, bool fast, bool forceDeinterlace)
        {
            source.AnalyzeDurationMs = fast ? 500 : 2000;
            source.SupportsDirectStream = fast && !forceDeinterlace;
            if (fast && !forceDeinterlace && source.MediaStreams != null)
            {
                // In ticket mode TVHeadend supplies no measured frame rate.
                // Keep actual stream details when they are available.
                foreach (var stream in source.MediaStreams)
                {
                    if (stream.Type == MediaStreamType.Video && stream.Index == -1 && string.IsNullOrEmpty(stream.Codec))
                    {
                        stream.RealFrameRate = null;
                    }
                }
            }
        }

        private async Task ProbeStream(MediaSourceInfo mediaSourceInfo, string channelId, CancellationToken cancellationToken)
        {
            var probeTicket = await _channelTicketHandler.GetProbeTicket(channelId, cancellationToken).ConfigureAwait(false);
            mediaSourceInfo.Path = _htsConnectionHandler.GetPlaybackUrl(probeTicket);

            MediaInfoRequest req = new MediaInfoRequest
            {
                MediaType = MediaBrowser.Model.Dlna.DlnaProfileType.Video,
                MediaSource = mediaSourceInfo,
                ExtractChapters = false,
            };

            var originalRuntime = mediaSourceInfo.RunTimeTicks;
            Stopwatch stopWatch = new Stopwatch();
            stopWatch.Start();
            MediaInfo info = await _mediaEncoder.GetMediaInfo(req, cancellationToken).ConfigureAwait(false);
            if (mediaSourceInfo.AnalyzeDurationMs == 500 && (info == null || info.MediaStreams.Count == 0))
            {
                throw new InvalidOperationException("The short probe returned no tracks");
            }

            stopWatch.Stop();
            TimeSpan ts = stopWatch.Elapsed;
            string elapsedTime = $"{ts.Hours:00}:{ts.Minutes:00}:{ts.Seconds:00}.{ts.Milliseconds / 10:00}";
            _logger.LogDebug("Probe RunTime {ElapsedTime}", elapsedTime);

            if (info != null)
            {
                _logger.LogDebug("Probe returned:");

                mediaSourceInfo.Bitrate = info.Bitrate;
                _logger.LogDebug("        BitRate:                    {BitRate}", info.Bitrate);

                mediaSourceInfo.Container = info.Container;
                _logger.LogDebug("        Container:                  {Container}", info.Container);

                mediaSourceInfo.MediaStreams = info.MediaStreams;
                _logger.LogDebug("        MediaStreams:               ");
                LogMediaStreamList(info.MediaStreams, "                       ");

                mediaSourceInfo.RunTimeTicks = info.RunTimeTicks;
                _logger.LogDebug("        RunTimeTicks:               {RunTimeTicks}", info.RunTimeTicks);

                mediaSourceInfo.Size = info.Size;
                _logger.LogDebug("        Size:                       {Size}", info.Size);

                mediaSourceInfo.Timestamp = info.Timestamp;
                _logger.LogDebug("        Timestamp:                  {Timestamp}", info.Timestamp);

                mediaSourceInfo.Video3DFormat = info.Video3DFormat;
                _logger.LogDebug("        Video3DFormat:              {Video3DFormat}", info.Video3DFormat);

                mediaSourceInfo.VideoType = info.VideoType;
                _logger.LogDebug("        VideoType:                  {VideoType}", info.VideoType);

                mediaSourceInfo.RequiresClosing = true;
                _logger.LogDebug("        RequiresClosing:            {RequiresClosing}", info.RequiresClosing);

                mediaSourceInfo.RequiresOpening = true;
                _logger.LogDebug("        RequiresOpening:            {RequiresOpening}", info.RequiresOpening);

                mediaSourceInfo.SupportsDirectPlay = true;
                _logger.LogDebug("        SupportsDirectPlay:         {SupportsDirectPlay}", info.SupportsDirectPlay);

                mediaSourceInfo.SupportsDirectStream = true;
                _logger.LogDebug("        SupportsDirectStream:       {SupportsDirectStream}", info.SupportsDirectStream);

                mediaSourceInfo.SupportsTranscoding = true;
                _logger.LogDebug("        SupportsTranscoding:        {SupportsTranscoding}", info.SupportsTranscoding);

                mediaSourceInfo.DefaultSubtitleStreamIndex = null;
                _logger.LogDebug("        DefaultSubtitleStreamIndex: n/a");

                if (!originalRuntime.HasValue)
                {
                    mediaSourceInfo.RunTimeTicks = null;
                    _logger.LogDebug("        Original runtime:           n/a");
                }

                var audioStream = mediaSourceInfo.MediaStreams.FirstOrDefault(i => i.Type == MediaStreamType.Audio);
                if (audioStream == null || audioStream.Index == -1)
                {
                    mediaSourceInfo.DefaultAudioStreamIndex = null;
                    _logger.LogDebug("        DefaultAudioStreamIndex:    n/a");
                }
                else
                {
                    mediaSourceInfo.DefaultAudioStreamIndex = audioStream.Index;
                    _logger.LogDebug("        DefaultAudioStreamIndex:    '{DefaultAudioStreamIndex}'", info.DefaultAudioStreamIndex);
                }
            }
            else
            {
                _logger.LogError("Cannot probe live TV channel {Id}", channelId);
            }
        }

        private void LogMediaStreamList(IReadOnlyList<MediaStream> theList, string prefix)
        {
            if (!_logger.IsEnabled(LogLevel.Debug))
            {
                return;
            }

            foreach (MediaStream i in theList)
            {
                LogMediaStream(i, prefix);
            }
        }

        private void LogMediaStream(MediaStream ms, string prefix)
        {
            _logger.LogDebug("{Prefix}AspectRatio             {AspectRatio}", prefix, ms.AspectRatio);
            _logger.LogDebug("{Prefix}AverageFrameRate        {AverageFrameRate}", prefix, ms.AverageFrameRate);
            _logger.LogDebug("{Prefix}BitDepth                {BitDepth}", prefix, ms.BitDepth);
            _logger.LogDebug("{Prefix}BitRate                 {BitRate}", prefix, ms.BitRate);
            _logger.LogDebug("{Prefix}ChannelLayout           {ChannelLayout}", prefix, ms.ChannelLayout); // Object
            _logger.LogDebug("{Prefix}Channels                {Channels}", prefix, ms.Channels);
            _logger.LogDebug("{Prefix}Codec                   {Codec}", prefix, ms.Codec); // Object
            _logger.LogDebug("{Prefix}CodecTag                {CodecTag}", prefix, ms.CodecTag); // Object
            _logger.LogDebug("{Prefix}Comment                 {Comment}", prefix, ms.Comment);
            _logger.LogDebug("{Prefix}DeliveryMethod          {DeliveryMethod}", prefix, ms.DeliveryMethod); // Object
            // _logger.LogDebug("{Prefix}ExternalId              {ExternalId}", prefix, ms.ExternalId);
            _logger.LogDebug("{Prefix}Height                  {Height}", prefix, ms.Height);
            _logger.LogDebug("{Prefix}Index                   {Index}", prefix, ms.Index);
            _logger.LogDebug("{Prefix}IsAnamorphic            {IsAnamorphic}", prefix, ms.IsAnamorphic);
            _logger.LogDebug("{Prefix}IsDefault               {IsDefault}", prefix, ms.IsDefault);
            _logger.LogDebug("{Prefix}IsExternal              {IsExternal}", prefix, ms.IsExternal);
            _logger.LogDebug("{Prefix}IsExternalUrl           {IsExternalUrl}", prefix, ms.IsExternalUrl);
            _logger.LogDebug("{Prefix}IsForced                {IsForced}", prefix, ms.IsForced);
            _logger.LogDebug("{Prefix}IsInterlaced            {IsInterlaced}", prefix, ms.IsInterlaced);
            _logger.LogDebug("{Prefix}IsTextSubtitleStream    {IsTextSubtitleStream}", prefix, ms.IsTextSubtitleStream);
            _logger.LogDebug("{Prefix}Language                {Language}", prefix, ms.Language);
            _logger.LogDebug("{Prefix}Level                   {Level}", prefix, ms.Level);
            _logger.LogDebug("{Prefix}PacketLength            {PacketLength}", prefix, ms.PacketLength);
            _logger.LogDebug("{Prefix}PixelFormat             {PixelFormat}", prefix, ms.PixelFormat);
            _logger.LogDebug("{Prefix}Profile                 {Profile}", prefix, ms.Profile);
            _logger.LogDebug("{Prefix}RealFrameRate           {RealFrameRate}", prefix, ms.RealFrameRate);
            _logger.LogDebug("{Prefix}RefFrames               {RefFrames}", prefix, ms.RefFrames);
            _logger.LogDebug("{Prefix}SampleRate              {SampleRate}", prefix, ms.SampleRate);
            _logger.LogDebug("{Prefix}Score                   {Score}", prefix, ms.Score);
            _logger.LogDebug("{Prefix}SupportsExternalStream  {SupportsExternalStream}", prefix, ms.SupportsExternalStream);
            _logger.LogDebug("{Prefix}Type                    {Type}", prefix, ms.Type); // Object
            _logger.LogDebug("{Prefix}Width                   {Width}", prefix, ms.Width);
            _logger.LogDebug("{Prefix}========================", prefix);
        }

        public async Task<List<MediaSourceInfo>> GetChannelStreamMediaSources(string channelId, CancellationToken cancellationToken)
        {
            var source = await GetChannelStream(channelId, string.Empty, cancellationToken).ConfigureAwait(false);
            return [source];
        }

        public Task<SeriesTimerInfo> GetNewTimerDefaultsAsync(CancellationToken cancellationToken, ProgramInfo? program = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new SeriesTimerInfo
            {
                PrePaddingSeconds = Plugin.Instance.Configuration.Pre_Padding,
                PostPaddingSeconds = Plugin.Instance.Configuration.Post_Padding,
                RecordAnyChannel = true,
                RecordAnyTime = true,
                RecordNewOnly = false
            });
        }

        public async Task<IEnumerable<ProgramInfo>> GetProgramsAsync(string channelId, DateTime startDateUtc, DateTime endDateUtc, CancellationToken cancellationToken)
        {
            int timeOut = await WaitForInitialLoadTask(cancellationToken).ConfigureAwait(false);
            if (timeOut == -1 || cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug("LiveTvService.GetProgramsAsync: call cancelled or timed out - returning empty list");
                return new List<ProgramInfo>();
            }

            GetEventsResponseHandler currGetEventsResponseHandler = new GetEventsResponseHandler(startDateUtc, endDateUtc, _logger, cancellationToken);

            var twtRes = await _htsConnectionHandler.GetEventsAsync(
                Convert.ToInt32(channelId, CultureInfo.InvariantCulture),
                ((DateTimeOffset)endDateUtc).ToUnixTimeSeconds(),
                _timeout,
                cancellationToken).ConfigureAwait(false);

            if (twtRes.HasTimeout)
            {
                _logger.LogDebug("LiveTvService.GetProgramsAsync: timeout reached while calling for events of channel '{Chanid}'", channelId);
                return new List<ProgramInfo>();
            }

            var programs = currGetEventsResponseHandler.GetEvents(twtRes.Result);

            _channelIcons.TryGetValue(channelId, out var icon);
            if (!System.IO.File.Exists(icon))
            {
                icon = null;
            }

            foreach (var program in programs)
            {
                program.ImageUrl = _htsConnectionHandler.ResolveImageUrl(program.ImageUrl);
                ApplyProgramIcon(program, icon);
            }

            return programs;
        }

        internal static void ApplyProgramIcon(ProgramInfo program, string? icon)
        {
            if (string.IsNullOrWhiteSpace(program.ImageUrl) && string.IsNullOrWhiteSpace(program.ImagePath))
            {
                program.ImagePath = icon;
            }

            program.HasImage = !string.IsNullOrWhiteSpace(program.ImagePath) || !string.IsNullOrWhiteSpace(program.ImageUrl);
        }

        public async Task<IEnumerable<SeriesTimerInfo>> GetSeriesTimersAsync(CancellationToken cancellationToken)
        {
            int timeOut = await WaitForInitialLoadTask(cancellationToken).ConfigureAwait(false);
            if (timeOut == -1 || cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug("LiveTvService.GetSeriesTimersAsync: call cancelled ot timed out - returning empty list");
                return new List<SeriesTimerInfo>();
            }

            return _htsConnectionHandler.BuildAutorecInfos(cancellationToken);
        }

        public async Task<IEnumerable<TimerInfo>> GetTimersAsync(CancellationToken cancellationToken)
        {
            // Retrieve the 'Pending' recordings

            int timeOut = await WaitForInitialLoadTask(cancellationToken).ConfigureAwait(false);
            if (timeOut == -1 || cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug("LiveTvService.GetTimersAsync: call cancelled or timed out - returning empty list");
                return new List<TimerInfo>();
            }

            return _htsConnectionHandler.BuildPendingTimersInfos(cancellationToken);
        }

        public Task ResetTuner(string id, CancellationToken cancellationToken)
        {
            throw new NotImplementedException();
        }

        public async Task UpdateSeriesTimerAsync(SeriesTimerInfo info, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(info);

            int timeOut = await WaitForInitialLoadTask(cancellationToken).ConfigureAwait(false);
            if (timeOut == -1 || cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug("LiveTvService.UpdateSeriesTimerAsync: call cancelled or timed out");
                return;
            }

            HTSMessage updateAutorecMessage = new HTSMessage();
            updateAutorecMessage.Method = "updateAutorecEntry";
            updateAutorecMessage.PutField("id", info.Id);
            BuildAutorecFields(updateAutorecMessage, info);

            await SendAutorecMessage(updateAutorecMessage, nameof(UpdateSeriesTimerAsync), cancellationToken).ConfigureAwait(false);
        }

        public async Task UpdateTimerAsync(TimerInfo updatedTimer, CancellationToken cancellationToken)
        {
            int timeOut = await WaitForInitialLoadTask(cancellationToken).ConfigureAwait(false);
            if (timeOut == -1 || cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug("LiveTvService.UpdateTimerAsync: call cancelled or timed out");
                return;
            }

            HTSMessage updateTimerMessage = new HTSMessage();
            updateTimerMessage.Method = "updateDvrEntry";
            updateTimerMessage.PutField("id", updatedTimer.Id);
            updateTimerMessage.PutField("startExtra", (long)(updatedTimer.PrePaddingSeconds / 60));
            updateTimerMessage.PutField("stopExtra", (long)(updatedTimer.PostPaddingSeconds / 60));

            var twtRes = await _htsConnectionHandler.RequestAsync(updateTimerMessage, _timeout, cancellationToken).ConfigureAwait(false);
            LastRecordingChange = DateTime.UtcNow;

            if (twtRes.HasTimeout)
            {
                _logger.LogError("LiveTvService.UpdateTimerAsync: can't update timer because the timeout was reached");
            }
            else
            {
                HTSMessage updateTimerResponse = twtRes.Result;
                bool success = updateTimerResponse.GetInt("success", 0) == 1;
                if (!success)
                {
                    if (updateTimerResponse.ContainsField("error"))
                    {
                        _logger.LogError("LiveTvService.UpdateTimerAsync: can't update timer: '{Why}'", updateTimerResponse.GetString("error"));
                    }
                    else if (updateTimerResponse.ContainsField("noaccess"))
                    {
                        _logger.LogError("LiveTvService.UpdateTimerAsync: can't update timer: '{Why}'", updateTimerResponse.GetString("noaccess"));
                    }
                }
            }
        }

        /***********/
        /* Helpers */
        /***********/

        private Task<int> WaitForInitialLoadTask(CancellationToken cancellationToken)
        {
            return _htsConnectionHandler.WaitForInitialLoad(cancellationToken);
        }
    }
}
