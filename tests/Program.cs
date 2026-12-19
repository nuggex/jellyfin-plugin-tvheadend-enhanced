using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using TVHeadEnd;
using TVHeadEnd.DataHelper;
using TVHeadEnd.HTSP;
using TVHeadEnd.HTSP.Responses;

if (args.Contains("--benchmark"))
{
    GuideBenchmark.Run();
    return;
}

static void Check(bool success)
{
    if (!success) throw new InvalidOperationException("Smoke check failed");
}

var defaults = new TVHeadEnd.Configuration.PluginConfiguration();
Check(!defaults.FastChannelSwitching);
var source = new MediaSourceInfo { MediaStreams = new List<MediaStream>
{
    new() { Type = MediaStreamType.Video, Index = -1, RealFrameRate = 50 },
    new() { Type = MediaStreamType.Video, Index = 0, RealFrameRate = 25, Codec = "h264" }
} };
LiveTvService.ConfigureSwitching(source, false, false);
Check(source.AnalyzeDurationMs == 2000 && !source.SupportsDirectStream && source.MediaStreams[0].RealFrameRate == 50);
LiveTvService.ConfigureSwitching(source, true, false);
Check(source.AnalyzeDurationMs == 500 && source.SupportsDirectStream && source.MediaStreams[0].RealFrameRate == null);
Check(source.MediaStreams[1].RealFrameRate == 25 && source.MediaStreams[1].Codec == "h264");
LiveTvService.ConfigureSwitching(source, true, true);
Check(!source.SupportsDirectStream);
Check(!defaults.EnableVideoCopy);
LiveTvService.ApplyVideoFormat(source, new MediaStream { Codec = "hevc" });
Check(!source.SupportsDirectStream);
LiveTvService.ApplyVideoFormat(source, new MediaStream { Codec = "h264", RealFrameRate = 25, IsInterlaced = true });
Check(source.RequiresOpening && source.RequiresClosing && source.SupportsDirectStream && source.MediaStreams[0].Codec == "h264" && source.MediaStreams[0].IsInterlaced);
Check(source.MediaStreams[0].RealFrameRate == 25 && source.MediaStreams[0].Index == -1);
Console.WriteLine("Fast switching defaults, analysis duration and stream compatibility passed");

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
var token = timeout.Token;
using var memory = new MemoryCache(new MemoryCacheOptions());
var probes = new VideoProbeCache(memory);
var probeReply = new TaskCompletionSource<MediaStream>(TaskCreationOptions.RunContinuationsAsynchronously);
int probeCalls = 0;
Task<MediaStream> Probe(string id, CancellationToken ct)
{
    Interlocked.Increment(ref probeCalls);
    return probeReply.Task.WaitAsync(ct);
}

using var firstViewer = new CancellationTokenSource();
var abandoned = probes.GetAsync("1", Probe, firstViewer.Token);
var sameChannel = probes.GetAsync("1", Probe, token);
await firstViewer.CancelAsync();
try { await abandoned; Check(false); }
catch (OperationCanceledException) when (firstViewer.IsCancellationRequested) { }
probeReply.SetResult(new MediaStream { Codec = "h264" });
Check((await sameChannel).Codec == "h264");
Check((await probes.GetAsync("1", Probe, token)).Codec == "h264" && probeCalls == 1);
await probes.GetAsync("2", Probe, token);
Check(probeCalls == 2);
Console.WriteLine("Shared video probes, independent cancellation and per-channel caching passed");

using var server = new TcpListener(IPAddress.Loopback, 0);
server.Start();
var port = ((IPEndPoint)server.LocalEndpoint).Port;
ConnectionMetadata published = null;
var subscription = new ConnectionMetadata(NullLoggerFactory.Instance, snapshot => published = snapshot);
using var connection = new HTSConnectionAsync(subscription, "test", "1", NullLoggerFactory.Instance);
await connection.OpenAsync("127.0.0.1", port, token);
using var peer = await server.AcceptTcpClientAsync(token);
using var stream = peer.GetStream();
async Task<HTSMessage> Read()
{
    var header = new byte[4];
    await stream.ReadExactlyAsync(header, token);
    var data = new byte[BinaryPrimitives.ReadInt32BigEndian(header)];
    await stream.ReadExactlyAsync(data, token);
    return HTSMessage.ParsePayload(data, NullLogger<HTSMessage>.Instance);
}

var auth = connection.AuthenticateAsync("test", "password", token);
var hello = await Read();
Check(hello.Method == "hello");
hello.PutField("htspversion", 44);
hello.PutField("webroot", "/tvh");
hello.PutField("challenge", new byte[32]);
await stream.WriteAsync(hello.BuildBytes(), token);
var login = await Read();
Check(login.Method == "authenticate" && login.GetByteArray("digest").Length == 20);
await stream.WriteAsync(login.BuildBytes(), token);
var enable = await Read();
Check(enable.Method == "enableAsyncMetadata");
var accepted = new HTSMessage();
accepted.PutField("seq", enable.GetInt("seq"));
await stream.WriteAsync(accepted.BuildBytes(), token);
Check(await auth && connection.GetWebRoot() == "/tvh");
Check(published == null);
await stream.WriteAsync(new HTSMessage { Method = "initialSyncCompleted" }.BuildBytes(), token);
await connection.InitialLoad.WaitAsync(token);

Check(published == subscription);
var helper = published.Channels;
var channel = new HTSMessage();
channel.PutField("channelId", 1);
channel.PutField("channelName", "test");
channel.PutField("channelIcon", "imagecache/1");
channel.PutField("services", new object[] { new Dictionary<string, object> { ["type"] = "hdtv" } });
HTSMessage Parse(HTSMessage msg) => HTSMessage.ParsePayload(msg.BuildBytes().AsSpan(4), NullLogger<HTSMessage>.Instance);
var guide = new GetEventsResponseHandler(DateTime.UnixEpoch, DateTime.UnixEpoch.AddHours(1), NullLogger<LiveTvService>.Instance, token);
var guideReply = new HTSMessage();
guideReply.PutField("events", new object[]
{
    new Dictionary<string, object> { ["start"] = 30, ["stop"] = 60, ["eventId"] = 3000000000L, ["summary"] = "Example" },
    new Dictionary<string, object> { ["start"] = 0, ["stop"] = long.MaxValue },
    new Dictionary<string, object> { ["start"] = 3610, ["stop"] = 3650 },
    new Dictionary<string, object> { ["stop"] = 3660 }
});
var singleEvent = guide.GetEvents(Parse(Parse(guideReply))).Single();
Check(singleEvent.Overview == "Example" && singleEvent.Id == "3000000000");
Check(!guide.GetEvents(new HTSMessage()).Any());
Console.WriteLine("Guide bounds, large event IDs and nested HTSP round trips passed");
helper.Add(Parse(channel));
Check(helper.BuildChannelInfos(token).Single().ImageUrl == "imagecache/1");
var update = new HTSMessage();
update.PutField("channelId", 1);
update.PutField("channelIcon", "imagecache/2");
helper.Add(Parse(update));
Check(helper.BuildChannelInfos(token).Single().ImageUrl == "imagecache/2");
helper.SetIncludeUnnumberedChannels(false);
Check(!helper.BuildChannelInfos(token).Any());
var number = new HTSMessage { Method = "channelUpdate" };
number.PutField("channelId", 1);
number.PutField("channelNumber", 10);
subscription.OnMessage(Parse(number));
Check(helper.BuildChannelInfos(token).Single().Name == "test");
var delete = new HTSMessage { Method = "channelDelete" };
delete.PutField("channelId", 1);
subscription.OnMessage(Parse(delete));
Check(!helper.BuildChannelInfos(token).Any());
var dvr = published.Recordings;
var recording = new HTSMessage();
recording.PutField("id", 1);
recording.PutField("title", "first");
dvr.DvrEntryAdd(Parse(recording));
Check(dvr.BuildDvrInfos(token).Single().Name == "first");
recording.PutField("title", "second");
dvr.DvrEntryUpdate(Parse(recording));
Check(dvr.BuildDvrInfos(token).Single().Name == "second");
var replacement = new ConnectionMetadata(NullLoggerFactory.Instance, snapshot => published = snapshot);
Check(published.Recordings.BuildDvrInfos(token).Any());
replacement.OnMessage(new HTSMessage { Method = "initialSyncCompleted" });
Check(!published.Recordings.BuildDvrInfos(token).Any());
dvr.DvrEntryDelete(Parse(recording));
Check(!dvr.BuildDvrInfos(token).Any());
Console.WriteLine("HTSP handshake, sync and channel/DVR cache updates passed");

var requests = Enumerable.Range(0, 32).Select(i =>
    connection.RequestAsync(new HTSMessage { Method = "test" + i }, TimeSpan.FromSeconds(5), token)).ToArray();
var responses = new List<byte[]>();
foreach (var request in requests)
{
    var message = await Read();
    message.PutField("values", new object[] { 256, -1, "Å", new Dictionary<string, object> { ["id"] = 65536 } });
    responses.Add(message.BuildBytes());
}

responses.Reverse();
foreach (var frame in responses)
{
    await stream.WriteAsync(frame.AsMemory(0, 2), token);
    await stream.WriteAsync(frame.AsMemory(2), token);
}

foreach (var (i, message) in (await Task.WhenAll(requests)).Index())
{
    Check(message.Method == "test" + i);
    var values = message.GetList("values");
    Check(values[0].ToString() == "256" && values[1].ToString() == "-1" && (string)values[2] == "Å");
    Check(((HTSMessage)values[3]).GetInt("id") == 65536);
}

using var cancel = new CancellationTokenSource();
var pending = connection.RequestAsync(new HTSMessage(), TimeSpan.FromMinutes(1), cancel.Token);
await Read();
await cancel.CancelAsync();
try { await pending.WaitAsync(token); Check(false); }
catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
try { await connection.RequestAsync(new HTSMessage(), TimeSpan.FromMilliseconds(50), token); Check(false); }
catch (TimeoutException) { }
await Read();
pending = connection.RequestAsync(new HTSMessage(), TimeSpan.FromMinutes(1), token);
await Read();
peer.Close();
try { await pending.WaitAsync(token); Check(false); }
catch (IOException) { }
Console.WriteLine("HTSP framing, concurrent responses, cancellation, timeout and disconnect passed");

int ticketRequests = 0;
var ticketReply = new TaskCompletionSource<TVHeadEnd.TimeoutHelper.TaskWithTimeoutResult<HTSMessage>>(TaskCreationOptions.RunContinuationsAsynchronously);
var tickets = new AccessTicketHandler(NullLoggerFactory.Instance, (_, _, ct) =>
{
    Interlocked.Increment(ref ticketRequests);
    return ticketReply.Task.WaitAsync(ct);
}, TimeSpan.FromSeconds(5), 0, TimeSpan.FromSeconds(15), TicketType.Channel);
var callers = new Task<Ticket>[32];
Parallel.For(0, callers.Length, i => callers[i] = tickets.GetTicket("42", token));
using var waiter = CancellationTokenSource.CreateLinkedTokenSource(token);
var waiting = tickets.GetTicket("42", waiter.Token);
await waiter.CancelAsync();
try { await waiting; Check(false); }
catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
var ticketMessage = new HTSMessage();
ticketMessage.PutField("path", "/stream");
ticketMessage.PutField("ticket", "example");
ticketReply.SetResult(new() { Result = ticketMessage });
Check((await Task.WhenAll(callers)).All(ticket => ticket.Path == "/stream"));
Check(ticketRequests == 1);
Console.WriteLine("Shared playback ticket and independent waiter cancellation passed");

var endpoint = new Uri($"http://127.0.0.1:{port}/tvh/");
var dvrTicket = new Ticket { Id = "42", Path = "/dvrfile/42", TicketParam = "abc&+?", Expires = DateTime.UtcNow.AddSeconds(15) };
var dvrSource = RecordingMediaSourceProvider.CreateSource("dvrSource", dvrTicket.GetUrl(endpoint));
Check(dvrSource.Path == endpoint.AbsoluteUri + "dvrfile/42?ticket=abc%26%2B%3F");
Check(dvrSource.RequiredHttpHeaders.Count == 0 && !dvrTicket.ToString().Contains(dvrTicket.TicketParam, StringComparison.Ordinal));
foreach (var path in new[] { "//example.org/x", "/../x", "/x?ticket=y", "/https://example.org/x", "/x#fragment" })
{
    try
    {
        (dvrTicket with { Path = path }).GetUrl(endpoint);
        throw new InvalidDataException("Invalid ticket path accepted");
    }
    catch (InvalidOperationException) { }
}
Check(ChannelIconCache.Resolve(endpoint, "https://user:password@example.org/x") == null);
Check(ChannelIconCache.Resolve(endpoint, "//example.org/x") == null);
Console.WriteLine("Recording tickets, path restrictions and credential-free image URLs passed");

var dir = Directory.CreateTempSubdirectory();
var credential = new NetworkCredential("test", "p@ss");
ChannelInfo[] Channels() => [new() { ImageUrl = "imagecache/1" }, new() { ImageUrl = "/imagecache/1" },
    new() { ImageUrl = "https://example.org/logo.png" }, new() { ImageUrl = "file:///tmp/icon.png" }];
async Task<ChannelInfo[]> Populate()
{
    var channels = Channels();
    await ChannelIconCache.PopulateAsync(channels, endpoint, credential, dir.FullName, NullLogger.Instance, token);
    Check(File.Exists(channels[0].ImagePath) && channels[0].ImagePath == channels[1].ImagePath);
    // Both newly downloaded and cached files must replace a previous remote URL
    // and match Jellyfin's stored primary path on subsequent guide refreshes.
    foreach (var channel in channels.Take(2))
    {
        Check(channel.HasImage == true && Path.IsPathFullyQualified(channel.ImagePath));
        Check(string.Equals(channel.ImageUrl, channel.ImagePath, StringComparison.Ordinal));
    }
    Check(channels[2].ImageUrl == "https://example.org/logo.png" && channels[3].ImageUrl == null);
    return channels;
}

try
{
    var icons = Populate();
    for (int attempt = 0; attempt < 2; attempt++)
    {
        using var http = await server.AcceptTcpClientAsync(token);
        using var reader = new StreamReader(http.GetStream());
        Check((await reader.ReadLineAsync(token)).StartsWith("GET /tvh/imagecache/1 ", StringComparison.Ordinal));
        bool authorized = false;
        while (await reader.ReadLineAsync(token) is { Length: > 0 } line)
            authorized |= line == "Authorization: Basic " + Convert.ToBase64String("test:p@ss"u8);
        Check(authorized == (attempt == 1));
        string reply = authorized ? "200 OK\r\nContent-Length: 8" : "401 Unauthorized\r\nWWW-Authenticate: Basic realm=\"test\"\r\nContent-Length: 0";
        await http.GetStream().WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {reply}\r\nConnection: close\r\n\r\n"), token);
        if (authorized) await http.GetStream().WriteAsync(new byte[] {137,80,78,71,13,10,26,10}, token);
    }

    var first = await icons;
    var program = new ProgramInfo();
    LiveTvService.ApplyProgramIcon(program, first[0].ImagePath);
    Check(program.HasImage == true && program.ImagePath == first[0].ImagePath && program.ImageUrl == null);
    var preview = new ProgramInfo { ImageUrl = "https://example.org/preview.jpg" };
    LiveTvService.ApplyProgramIcon(preview, first[0].ImagePath);
    Check(preview.HasImage == true && string.IsNullOrEmpty(preview.ImagePath));
    var missing = new ProgramInfo();
    LiveTvService.ApplyProgramIcon(missing, null);
    Check(missing.HasImage == false);
    server.Stop();
    Check((await Populate())[0].ImagePath == first[0].ImagePath);
    File.SetLastWriteTimeUtc(first[0].ImagePath, DateTime.UtcNow.AddDays(-2));
    Check((await Populate())[0].ImagePath == first[0].ImagePath);
    Console.WriteLine("Authenticated, shared, cached and external channel icons passed");
}
finally { dir.Delete(true); }
