using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.LiveTv;
using Microsoft.Extensions.Logging;

namespace TVHeadEnd;

internal static class ChannelIconCache
{
    internal static Uri? Resolve(Uri endpoint, string? image)
    {
        if (string.IsNullOrWhiteSpace(image))
        {
            return null;
        }

        string path = image.Trim();
        if (path.StartsWith("//", StringComparison.Ordinal) || path.Contains('\\', StringComparison.Ordinal)
            || !Uri.TryCreate(endpoint, path.TrimStart('/'), out var uri)
            || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length != 0)
        {
            return null;
        }

        return uri;
    }

    internal static async Task PopulateAsync(
        IEnumerable<ChannelInfo> channels,
        Uri endpoint,
        NetworkCredential credentials,
        string directory,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            CheckCertificateRevocationList = true,
            Credentials = credentials,
            PreAuthenticate = true
        };
        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = 4 * 1024 * 1024
        };

        // Multiple channels can share an icon. Fetch each resource once per refresh.
        var groups = new Dictionary<Uri, List<ChannelInfo>>();
        foreach (var channel in channels)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = Resolve(endpoint, channel.ImageUrl);
            channel.ImageUrl = null;
            channel.HasImage = false;
            if (uri == null)
            {
                continue;
            }

            if (!endpoint.IsBaseOf(uri))
            {
                // Leave external HTTP(S) icons to Jellyfin. Never send TVH credentials there.
                channel.ImageUrl = uri.AbsoluteUri;
                channel.HasImage = true;
                continue;
            }

            if (!groups.TryGetValue(uri, out var group))
            {
                group = new List<ChannelInfo>();
                groups.Add(uri, group);
            }

            group.Add(channel);
        }

        // A failed HTTP endpoint should not delay an otherwise healthy HTSP guide
        // by ten seconds per batch. Continue applying local icons after the deadline.
        using var downloads = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        downloads.CancelAfter(TimeSpan.FromSeconds(30));
        var options = new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = 4 };
        await Parallel.ForEachAsync(groups, options, async (pair, token) =>
        {
            string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pair.Key.AbsoluteUri)));
            try
            {
                Directory.CreateDirectory(directory);
                string? path = FindIcon(directory, key);
                if (!downloads.IsCancellationRequested && (path == null || File.GetLastWriteTimeUtc(path) < DateTime.UtcNow.AddDays(-1)))
                {
                    try
                    {
                        byte[] bytes = await client.GetByteArrayAsync(pair.Key, downloads.Token).ConfigureAwait(false);
                        string target = Path.Combine(directory, key + Extension(bytes));
                        string temporary = target + "." + Guid.NewGuid().ToString("N");
                        try
                        {
                            await File.WriteAllBytesAsync(temporary, bytes, token).ConfigureAwait(false);
                            File.Move(temporary, target, true);
                            path = target;
                        }
                        finally
                        {
                            File.Delete(temporary);
                        }
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        logger.LogWarning("Cannot refresh TVHeadend icon for channel {Id} ({Error}, HTTP {Status})", pair.Value[0].Id, ex.GetType().Name, (ex as HttpRequestException)?.StatusCode);
                    }
                }

                foreach (var channel in pair.Value)
                {
                    // Jellyfin 12.4 compares ImageUrl with the stored primary path before
                    // applying ImagePath. Use the same local path to replace stale icons once.
                    channel.ImageUrl = path;
                    channel.ImagePath = path;
                    channel.HasImage = path != null;
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                logger.LogWarning("Cannot access TVHeadend icon cache for channel {Id} ({Error})", pair.Value[0].Id, ex.GetType().Name);
            }
        }).ConfigureAwait(false);
    }

    private static string? FindIcon(string directory, string key)
    {
        string? latest = null;
        foreach (var extension in new[] { ".png", ".jpg", ".gif", ".webp", ".bmp" })
        {
            var path = Path.Combine(directory, key + extension);
            if (File.Exists(path) && (latest == null || File.GetLastWriteTimeUtc(path) > File.GetLastWriteTimeUtc(latest)))
            {
                latest = path;
            }
        }

        return latest;
    }

    private static string Extension(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
        {
            return ".png";
        }

        if (bytes is [0xff, 0xd8, 0xff, ..])
        {
            return ".jpg";
        }

        if (bytes.StartsWith("GIF8"u8))
        {
            return ".gif";
        }

        if (bytes.StartsWith("RIFF"u8) && bytes.Length >= 12 && bytes[8..].StartsWith("WEBP"u8))
        {
            return ".webp";
        }

        if (bytes.StartsWith("BM"u8))
        {
            return ".bmp";
        }

        throw new InvalidDataException("Unsupported channel icon format");
    }
}
