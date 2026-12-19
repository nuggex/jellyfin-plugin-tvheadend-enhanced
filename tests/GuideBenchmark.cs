using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using TVHeadEnd;
using TVHeadEnd.HTSP;
using TVHeadEnd.HTSP.Responses;

internal static class GuideBenchmark
{
    internal static void Run()
    {
        const int channels = 91;
        const int size = 164;
        var start = DateTime.UnixEpoch.AddDays(20000);
        var events = Enumerable.Range(0, size).Select(i => new Dictionary<string, object>
        {
            ["channelId"] = 1001, ["eventId"] = i + 1,
            ["start"] = 1728000000 + i * 1800, ["stop"] = 1728001800 + i * 1800,
            ["title"] = "Example programme", ["description"] = new string('a', 180),
            ["subtitle"] = "Episode", ["contentType"] = 16, ["episodeNumber"] = i + 1,
            ["seasonNumber"] = 2, ["serieslinkUri"] = "series/test"
        }).ToArray();
        var message = new HTSMessage();
        message.PutField("events", events);
        var frame = message.BuildBytes();
        for (int pass = 0; pass < 9; pass++)
        {
            var allocated = GC.GetAllocatedBytesForCurrentThread();
            var timer = Stopwatch.StartNew();
            int count = 0;
            for (int i = 0; i < channels; i++)
            {
                var response = HTSMessage.ParsePayload(frame.AsSpan(4), NullLogger<HTSMessage>.Instance);
                var handler = new GetEventsResponseHandler(start, start.AddDays(7), NullLogger<LiveTvService>.Instance, CancellationToken.None);
                count += handler.GetEvents(response).Count();
            }

            timer.Stop();
            var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
            if (count != channels * size) throw new InvalidOperationException();
            if (pass >= 4) Console.WriteLine($"{count} events: {timer.Elapsed.TotalMilliseconds:F1} ms, {bytes:N0} bytes");
        }
    }
}
