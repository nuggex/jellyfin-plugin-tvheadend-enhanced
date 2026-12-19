using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace TVHeadEnd;

/// <summary>
/// Resolve recordings during playback. Jellyfin persists static channel sources
/// and caches IRequiresMediaInfoCallback results longer than some TVH tickets live.
/// </summary>
public sealed class RecordingMediaSourceProvider : IMediaSourceProvider
{
    private readonly HTSConnectionHandler _connection;
    private readonly AccessTicketHandler _tickets;
    private readonly Guid _channelId;

    public RecordingMediaSourceProvider(HTSConnectionHandler connection, ILibraryManager library, ILoggerFactory loggerFactory)
    {
        _connection = connection;
        _channelId = library.GetNewItemId("Channel " + RecordingsChannel.ChannelName, typeof(Channel));
        _tickets = new AccessTicketHandler(loggerFactory, connection.RequestAsync, TimeSpan.FromSeconds(10), 2, TimeSpan.FromSeconds(15), TicketType.Recording);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<MediaSourceInfo>> GetMediaSources(BaseItem item, CancellationToken cancellationToken)
    {
        if (item.SourceType != SourceType.Channel || item.ChannelId != _channelId || item.IsFolder
            || !uint.TryParse(item.ExternalId, NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            return [];
        }

        var ticket = await _tickets.GetTicket(item.ExternalId, cancellationToken).ConfigureAwait(false);
        return [CreateSource(item.Id.ToString("N"), _connection.GetPlaybackUrl(ticket))];
    }

    internal static MediaSourceInfo CreateSource(string id, string url)
    {
        return new MediaSourceInfo
        {
            Path = url,
            Protocol = MediaProtocol.Http,
            Id = id,
            Container = "mpegts",
            AnalyzeDurationMs = 2000,
            MediaStreams = new List<MediaStream>
            {
                new() { Type = MediaStreamType.Video, Index = -1, IsInterlaced = true, RealFrameRate = 50.0F },
                new() { Type = MediaStreamType.Audio, Index = -1 }
            }
        };
    }

    /// <inheritdoc />
    public Task<ILiveStream> OpenMediaSource(string openToken, List<ILiveStream> currentLiveStreams, CancellationToken cancellationToken)
    {
        // Recording sources are already playable and never issue an open token.
        throw new NotSupportedException();
    }
}
