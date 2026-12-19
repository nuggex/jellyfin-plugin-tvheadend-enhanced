using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Caching.Memory;

namespace TVHeadEnd;

/// <summary>
/// Share one bounded probe per channel. A cancelled waiter must not
/// interrupt the probe for another player opening the same channel.
/// </summary>
internal sealed class VideoProbeCache(IMemoryCache cache)
{
    private readonly Dictionary<string, Lazy<Task<MediaStream?>>> _pending = new();

    internal async Task<MediaStream?> GetAsync(
        string channelId,
        Func<string, CancellationToken, Task<MediaStream?>> probe,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = (this, channelId);
        Lazy<Task<MediaStream?>> pending;
        lock (_pending)
        {
            if (cache.TryGetValue(key, out MediaStream? cached))
            {
                return cached;
            }

            if (!_pending.TryGetValue(channelId, out pending!))
            {
                pending = new Lazy<Task<MediaStream?>>(() => RunAsync(channelId, probe));
                _pending.Add(channelId, pending);
            }
        }

        return await pending.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<MediaStream?> RunAsync(string channelId, Func<string, CancellationToken, Task<MediaStream?>> probe)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var video = await probe(channelId, timeout.Token).ConfigureAwait(false);
            cache.Set((this, channelId), video, video == null ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(30));
            return video;
        }
        finally
        {
            lock (_pending)
            {
                _pending.Remove(channelId);
            }
        }
    }
}
