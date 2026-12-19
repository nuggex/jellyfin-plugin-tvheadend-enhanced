using System;
using Microsoft.Extensions.Logging;
using TVHeadEnd.HTSP;

namespace TVHeadEnd.DataHelper;

/// <summary>
/// A single HTSP subscription. Publish its snapshot only after the server
/// has finished sending the initial channel, DVR and timer lists.
/// </summary>
internal sealed class ConnectionMetadata : IHTSConnectionListener
{
    private readonly ILogger<ConnectionMetadata> _logger;
    private readonly Action<ConnectionMetadata> _publish;
    private bool _ready;

    internal ConnectionMetadata(ILoggerFactory factory, Action<ConnectionMetadata> publish)
    {
        _logger = factory.CreateLogger<ConnectionMetadata>();
        _publish = publish;
        Channels = new ChannelDataHelper(factory.CreateLogger<ChannelDataHelper>());
        Recordings = new DvrDataHelper(factory.CreateLogger<DvrDataHelper>());
        Timers = new AutorecDataHelper(factory.CreateLogger<AutorecDataHelper>());
    }

    internal ChannelDataHelper Channels { get; }

    internal DvrDataHelper Recordings { get; }

    internal AutorecDataHelper Timers { get; }

    public void OnError(Exception ex)
    {
        _logger.LogError(ex, "HTSP connection lost");
    }

    public void OnMessage(HTSMessage response)
    {
        switch (response.Method)
        {
            case "initialSyncCompleted" when !_ready:
                _ready = true;
                _publish(this);
                break;
            case "channelAdd":
            case "channelUpdate":
                Channels.Add(response);
                break;
            case "channelDelete":
                Channels.Delete(response.GetInt("channelId"));
                break;
            case "dvrEntryAdd":
                Recordings.DvrEntryAdd(response);
                break;
            case "dvrEntryUpdate":
                Recordings.DvrEntryUpdate(response);
                break;
            case "dvrEntryDelete":
                Recordings.DvrEntryDelete(response);
                break;
            case "autorecEntryAdd":
                Timers.AutorecEntryAdd(response);
                break;
            case "autorecEntryUpdate":
                Timers.AutorecEntryUpdate(response);
                break;
            case "autorecEntryDelete":
                Timers.AutorecEntryDelete(response);
                break;
        }
    }
}
