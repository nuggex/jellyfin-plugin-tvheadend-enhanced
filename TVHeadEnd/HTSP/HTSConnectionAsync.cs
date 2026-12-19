using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TVHeadEnd.Helper;

namespace TVHeadEnd.HTSP
{
    public sealed class HTSConnectionAsync : IDisposable
    {
        private readonly IHTSConnectionListener _listener;
        private readonly string _clientName;
        private readonly string _clientVersion;
        private readonly ILoggerFactory _loggerFactory;
        private readonly ILogger<HTSConnectionAsync> _logger;

        private readonly SemaphoreSlim _writer = new(1, 1);
        private readonly ConcurrentDictionary<int, TaskCompletionSource<HTSMessage>> _pending = new();
        private readonly TaskCompletionSource _initialLoad = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TcpClient _client = new();
        private int _stopped;
        private int _seq;

        private int _serverProtocolVersion;
        private string? _servername;
        private string? _serverversion;
        private string? _webRoot;

        public HTSConnectionAsync(IHTSConnectionListener listener, string clientName, string clientVersion, ILoggerFactory loggerFactory)
        {
            _loggerFactory = loggerFactory;
            _logger = loggerFactory.CreateLogger<HTSConnectionAsync>();

            _listener = listener;
            _clientName = clientName;
            _clientVersion = clientVersion;
        }

        internal Task InitialLoad => _initialLoad.Task;

        public void Stop()
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0)
            {
                return;
            }

            _client.Dispose();
            _initialLoad.TrySetCanceled();
            foreach (var request in _pending.Values)
            {
                request.TrySetException(new IOException("HTSP disconnected"));
            }
        }

        public bool NeedsRestart() => Volatile.Read(ref _stopped) != 0;

        public async Task OpenAsync(string hostname, int port, CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                await _client.ConnectAsync(hostname, port, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Timed out connecting to TVHeadend", ex);
            }

            _ = ReceiveAsync();
        }

        public async Task<bool> AuthenticateAsync(string username, string password, CancellationToken cancellationToken)
        {
            _logger.LogDebug("[TVHclient] HTSConnectionAsync.authenticate: start");

            HTSMessage helloMessage = new HTSMessage();
            helloMessage.Method = "hello";
            helloMessage.PutField("clientname", _clientName);
            helloMessage.PutField("clientversion", _clientVersion);
            helloMessage.PutField("htspversion", HTSMessage.HtspVersion);
            helloMessage.PutField("username", username);

            HTSMessage helloResponse = await RequestAsync(helloMessage, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
            if (helloResponse != null)
            {
                if (helloResponse.ContainsField("htspversion"))
                {
                    _serverProtocolVersion = helloResponse.GetInt("htspversion");
                }
                else
                {
                    _serverProtocolVersion = -1;
                    _logger.LogDebug("[TVHclient] HTSConnectionAsync.authenticate: hello didn't include required field 'htspversion' - htsp incorrectly implemented by tvheadend");
                }

                // TVHeadend only sends "webroot" when it is actually configured behind a
                // path prefix; its absence means the server is served from the root.
                _webRoot = helloResponse.GetString("webroot", null);

                if (helloResponse.ContainsField("servername"))
                {
                    _servername = helloResponse.GetString("servername");
                }
                else
                {
                    _servername = "n/a";
                    _logger.LogDebug("[TVHclient] HTSConnectionAsync.authenticate: hello didn't include required field 'servername' - htsp incorrectly implemented by tvheadend");
                }

                if (helloResponse.ContainsField("serverversion"))
                {
                    _serverversion = helloResponse.GetString("serverversion");
                }
                else
                {
                    _serverversion = "n/a";
                    _logger.LogDebug("[TVHclient] HTSConnectionAsync.authenticate: hello didn't include required field 'serverversion' - htsp incorrectly implemented by tvheadend");
                }

                byte[] salt;
                if (helloResponse.ContainsField("challenge"))
                {
                    salt = helloResponse.GetByteArray("challenge");
                }
                else
                {
                    salt = Array.Empty<byte>();
                    _logger.LogInformation("[TVHclient] HTSConnectionAsync.authenticate: hello didn't include required field 'challenge' - htsp incorrectly implemented by tvheadend");
                }

                byte[] digest = SHA1Helper.GenerateSaltedSHA1(password, salt);
                HTSMessage authMessage = new HTSMessage();
                authMessage.Method = "authenticate";
                authMessage.PutField("username", username);
                authMessage.PutField("digest", digest);
                HTSMessage authResponse = await RequestAsync(authMessage, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
                if (authResponse != null)
                {
                    bool auth = !authResponse.ContainsField("error") && authResponse.GetInt("noaccess", 0) == 0;
                    if (auth)
                    {
                        HTSMessage enableAsyncMetadataMessage = new HTSMessage();
                        enableAsyncMetadataMessage.Method = "enableAsyncMetadata";
                        var subscription = await RequestAsync(enableAsyncMetadataMessage, TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
                        if (subscription.ContainsField("error") || subscription.GetInt("noaccess", 0) != 0)
                        {
                            throw new InvalidOperationException("TVHeadend rejected the metadata subscription");
                        }
                    }

                    _logger.LogDebug("[TVHclient] HTSConnectionAsync.authenticate: authenticated = {M}", auth);
                    return auth;
                }
            }

            _logger.LogError("[TVHclient] HTSConnectionAsync.authenticate: no hello response");
            return false;
        }

        /// <summary>
        /// Gets the highest HTSP version the server itself supports.
        /// </summary>
        /// <remarks>
        /// This is the raw <c>htspversion</c> from the hello response, which reports the server's
        /// own maximum rather than the agreed version. Use <see cref="GetNegotiatedProtocolVersion"/>
        /// to decide which fields the connection will actually carry.
        /// </remarks>
        /// <returns>The server's maximum supported HTSP version.</returns>
        public int GetServerProtocolVersion()
        {
            return _serverProtocolVersion;
        }

        /// <summary>
        /// Gets the HTSP version actually in effect for this connection.
        /// </summary>
        /// <remarks>
        /// TVHeadend applies <c>min(server version, requested version)</c> internally and does not
        /// report the result, so the same minimum is computed here.
        /// </remarks>
        /// <returns>The negotiated HTSP version.</returns>
        public int GetNegotiatedProtocolVersion()
        {
            return Math.Min(_serverProtocolVersion, (int)HTSMessage.HtspVersion);
        }

        public string? GetServername()
        {
            return _servername;
        }

        public string? GetServerversion()
        {
            return _serverversion;
        }

        /// <summary>
        /// Gets the web root TVHeadend reported during the HTSP handshake.
        /// </summary>
        /// <returns>The server's web root, or <c>null</c> if it serves from the root.</returns>
        public string? GetWebRoot()
        {
            return _webRoot;
        }

        public async Task<HTSMessage> RequestAsync(HTSMessage message, TimeSpan timeout, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var completion = new TaskCompletionSource<HTSMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            int sequence;
            do
            {
                sequence = Interlocked.Increment(ref _seq);
            }
            while (!_pending.TryAdd(sequence, completion));

            try
            {
                if (NeedsRestart())
                {
                    throw new IOException("HTSP disconnected");
                }

                message.PutField("seq", sequence);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(timeout);
                await WriteAsync(message, deadline.Token).ConfigureAwait(false);
                return await completion.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("HTSP response timed out", ex);
            }
            finally
            {
                _pending.TryRemove(sequence, out _);
            }
        }

        private async Task WriteAsync(HTSMessage message, CancellationToken cancellationToken)
        {
            var bytes = message.BuildBytes();
            await _writer.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _client.GetStream().WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // A partial frame cannot be retried on this stream.
                Stop();
                throw;
            }
            finally
            {
                _writer.Release();
            }
        }

        private async Task ReceiveAsync()
        {
            var logger = _loggerFactory.CreateLogger<HTSMessage>();
            try
            {
                var stream = _client.GetStream();
                byte[] header = new byte[4];
                while (!NeedsRestart())
                {
                    await stream.ReadExactlyAsync(header).ConfigureAwait(false);
                    int length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header);
                    if (length < 0 || length > 128 * 1024 * 1024)
                    {
                        throw new InvalidDataException("Invalid HTSP frame length");
                    }

                    HTSMessage response;
                    byte[] data = System.Buffers.ArrayPool<byte>.Shared.Rent(length);
                    try
                    {
                        await stream.ReadExactlyAsync(data.AsMemory(0, length)).ConfigureAwait(false);
                        response = HTSMessage.ParsePayload(data.AsSpan(0, length), logger);
                    }
                    finally
                    {
                        System.Buffers.ArrayPool<byte>.Shared.Return(data);
                    }

                    if (response.ContainsField("seq"))
                    {
                        int seqNo = response.GetInt("seq");
                        if (_pending.TryGetValue(seqNo, out var completion))
                        {
                            completion.TrySetResult(response);
                        }
                    }
                    else
                    {
                        _listener.OnMessage(response);
                        if (response.Method == "initialSyncCompleted")
                        {
                            _initialLoad.TrySetResult();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (!NeedsRestart())
                {
                    Stop();
                    _listener.OnError(ex);
                }
            }
        }

        public void Dispose()
        {
            Stop();
            _writer.Dispose();
        }
    }
}
