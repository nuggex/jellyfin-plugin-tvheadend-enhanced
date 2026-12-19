using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.LiveTv;
using Microsoft.Extensions.Logging;
using TVHeadEnd.DataHelper;
using TVHeadEnd.HTSP;
using TVHeadEnd.TimeoutHelper;

namespace TVHeadEnd
{
    public class HTSConnectionHandler : IDisposable
    {
        /// <summary>
        /// DVR_PRIO_IMPORTANT - the lowest value TVHeadend accepts for a recording priority.
        /// </summary>
        private const int DvrPriorityImportant = 0;

        /// <summary>
        /// DVR_PRIO_NORMAL - the fallback used when the configured priority is out of range.
        /// </summary>
        private const int DvrPriorityNormal = 2;

        /// <summary>
        /// DVR_PRIO_NOTSET - leaves the priority to the TVHeadend DVR configuration.
        /// </summary>
        private const int DvrPriorityNotSet = 5;

        private readonly SemaphoreSlim _guideSlots = new(4, 4);
        private readonly Dictionary<(int Channel, long End, CancellationToken Token), Task<TaskWithTimeoutResult<HTSMessage>>> _guideRequests = new();
        private readonly SemaphoreSlim _connectionGate = new(1, 1);

        private readonly ILoggerFactory _loggerFactory;
        private readonly ILogger<HTSConnectionHandler> _logger;

        private readonly object _configurationLock = new();

        private volatile ConnectionMetadata? _metadata;
        private bool _includeUnnumberedChannels;
        private volatile bool _configured;

        private HTSConnectionAsync? _htsConnection;
        private int _priority;
        private string _profile = string.Empty;
        private Uri _endpoint = null!;
        private string _channelType = string.Empty;
        private string _tvhServerName = string.Empty;
        private int _httpPort;
        private int _htspPort;
        private string _webRoot = string.Empty;
        private string _userName = string.Empty;
        private string _password = string.Empty;
        private bool _enableSubsMaudios;
        private bool _forceDeinterlace;

        private LiveTvService? _liveTvService;

        public HTSConnectionHandler(ILoggerFactory loggerFactory)
        {
            _loggerFactory = loggerFactory;
            _logger = loggerFactory.CreateLogger<HTSConnectionHandler>();
        }

        private ConnectionMetadata Metadata => _metadata ?? throw new InvalidOperationException("TVHeadend has not completed initial synchronization");

        public void SetLiveTvService(LiveTvService liveTvService)
        {
            _liveTvService = liveTvService;
        }

        public LiveTvService? GetLiveTvService()
        {
            return _liveTvService;
        }

        public async Task<int> WaitForInitialLoad(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var connection = await EnsureConnectionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await connection.InitialLoad.WaitAsync(TimeSpan.FromMinutes(15), cancellationToken).ConfigureAwait(false);
                return 0;
            }
            catch (TimeoutException)
            {
                connection.Stop();
                return -1;
            }
        }

        private void Init()
        {
            if (_configured)
            {
                return;
            }

            lock (_configurationLock)
            {
                if (!_configured)
                {
                    ReadConfiguration();
                    _configured = true;
                }
            }
        }

        private void ReadConfiguration()
        {
            var config = Plugin.Instance.Configuration;

            _logger.LogDebug("[TVHclient] HTSConnectionHandler - Config initialized");

            if (string.IsNullOrEmpty(config.TVH_ServerName))
            {
                const string Message = "[TVHclient] HTSConnectionHandler.EnsureConnection: TVH server name must be configured";
                _logger.LogError(Message);
                throw new InvalidOperationException(Message);
            }

            if (string.IsNullOrEmpty(config.Username))
            {
                const string Message = "[TVHclient] HTSConnectionHandler.EnsureConnection: username must be configured";
                _logger.LogError(Message);
                throw new InvalidOperationException(Message);
            }

            if (string.IsNullOrEmpty(config.Password))
            {
                const string Message = "[TVHclient] HTSConnectionHandler.EnsureConnection: password must be configured";
                _logger.LogError(Message);
                throw new InvalidOperationException(Message);
            }

            _priority = config.Priority;
            _profile = config.Profile.Trim();
            _channelType = config.ChannelType.Trim();
            _enableSubsMaudios = config.EnableSubsMaudios;
            _forceDeinterlace = config.ForceDeinterlace;

            if (_priority < DvrPriorityImportant || _priority > DvrPriorityNotSet)
            {
                _priority = DvrPriorityNormal;
                _logger.LogWarning(
                    "[TVHclient] HTSConnectionHandler.Init: priority {ConfiguredPriority} is out of range [{Lowest}-{Highest}] - using {Fallback} (normal)",
                    config.Priority,
                    DvrPriorityImportant,
                    DvrPriorityNotSet,
                    DvrPriorityNormal);
            }

            _tvhServerName = config.TVH_ServerName.Trim();
            _httpPort = config.HTTP_Port;
            _htspPort = config.HTSP_Port;

            _userName = config.Username.Trim();
            _password = config.Password;

            _endpoint = BuildEndpoint();
            _includeUnnumberedChannels = config.IncludeUnnumberedChannels;
        }

        /// <summary>
        /// Trims a web root into the '' or '/prefix' form used when building URLs.
        /// </summary>
        /// <param name="webRoot">The raw web root.</param>
        /// <returns>The normalized web root.</returns>
        private static string NormalizeWebRoot(string? webRoot)
        {
            if (string.IsNullOrWhiteSpace(webRoot))
            {
                return string.Empty;
            }

            string trimmed = webRoot.Trim().TrimEnd('/');

            if (trimmed.Length == 0)
            {
                return string.Empty;
            }

            return trimmed.StartsWith('/') ? trimmed : "/" + trimmed;
        }

        /// <summary>
        /// Adopts the web root TVHeadend reported during the handshake.
        /// </summary>
        /// <remarks>
        /// The server knows its own path prefix, so it is the only source for this value; an
        /// absent field means TVHeadend is served from the root. The HTTP URLs are rebuilt
        /// because they are assembled in Init(), before a connection exists.
        /// </remarks>
        /// <param name="reportedWebRoot">The web root from the hello response.</param>
        private void ApplyServerWebRoot(string? reportedWebRoot)
        {
            string resolved = NormalizeWebRoot(reportedWebRoot);

            if (string.Equals(resolved, _webRoot, StringComparison.Ordinal))
            {
                return;
            }

            _logger.LogInformation(
                "[TVHclient] HTSConnectionHandler: TVHeadend reported web root '{ReportedWebRoot}'",
                resolved);

            _webRoot = resolved;
            _endpoint = BuildEndpoint();
        }

        private Uri BuildEndpoint()
        {
            if (Uri.CheckHostName(_tvhServerName) == UriHostNameType.Unknown)
            {
                throw new InvalidOperationException("TVHeadend requires a hostname or IP address without credentials or a URL scheme");
            }

            return new UriBuilder(Uri.UriSchemeHttp, _tvhServerName, _httpPort, _webRoot + "/").Uri;
        }

        internal string GetPlaybackUrl(Ticket ticket) => ticket.GetUrl(_endpoint);

        public string? ResolveImageUrl(string? image)
        {
            return ChannelIconCache.Resolve(_endpoint, image)?.AbsoluteUri;
        }

        internal Task PopulateChannelIconsAsync(IEnumerable<ChannelInfo> channels, CancellationToken cancellationToken)
        {
            return ChannelIconCache.PopulateAsync(
                channels,
                _endpoint,
                new System.Net.NetworkCredential(_userName, _password),
                Plugin.Instance.IconDirectory,
                _logger,
                cancellationToken);
        }

        private async Task<HTSConnectionAsync> EnsureConnectionAsync(CancellationToken cancellationToken)
        {
            await _connectionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                Init();
                if (_htsConnection != null && !_htsConnection.NeedsRestart())
                {
                    return _htsConnection;
                }

                _htsConnection?.Dispose();
                var version = typeof(HTSConnectionHandler).Assembly.GetName().Version;
                var metadata = new ConnectionMetadata(_loggerFactory, snapshot => _metadata = snapshot);
                metadata.Channels.SetChannelType4Other(_channelType);
                metadata.Channels.SetIncludeUnnumberedChannels(_includeUnnumberedChannels);
                var connection = new HTSConnectionAsync(metadata, "Jellyfin-TVHeadend", version?.ToString() ?? "unknown", _loggerFactory);
                _htsConnection = connection;
                try
                {
                    await connection.OpenAsync(_tvhServerName, _htspPort, cancellationToken).ConfigureAwait(false);
                    if (!await connection.AuthenticateAsync(_userName, _password, cancellationToken).ConfigureAwait(false))
                    {
                        throw new InvalidOperationException("TVHeadend authentication failed");
                    }

                    ApplyServerWebRoot(connection.GetWebRoot());
                    _logger.LogInformation("Connected to {ServerName} {ServerVersion}, HTSP version {Version}", connection.GetServername(), connection.GetServerversion(), connection.GetNegotiatedProtocolVersion());
                    return connection;
                }
                catch
                {
                    connection.Stop();
                    throw;
                }
            }
            finally
            {
                _connectionGate.Release();
            }
        }

        // A refresh can query the same channel for different start dates. HTSP only
        // receives the end time. Share the reply within the same cancellation scope.
        internal async Task<TaskWithTimeoutResult<HTSMessage>> GetEventsAsync(int channel, long end, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var key = (channel, end, cancellationToken);
            Task<TaskWithTimeoutResult<HTSMessage>> request;
            lock (_guideRequests)
            {
                if (!_guideRequests.TryGetValue(key, out request!))
                {
                    request = QueryEventsAsync(channel, end, timeout, cancellationToken);
                    _guideRequests.Add(key, request);
                }
            }

            try
            {
                return await request.ConfigureAwait(false);
            }
            finally
            {
                lock (_guideRequests)
                {
                    if (_guideRequests.TryGetValue(key, out var current) && current == request)
                    {
                        _guideRequests.Remove(key);
                    }
                }
            }
        }

        private async Task<TaskWithTimeoutResult<HTSMessage>> QueryEventsAsync(int channel, long end, TimeSpan timeout, CancellationToken cancellationToken)
        {
            await _guideSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var query = new HTSMessage { Method = "getEvents" };
                query.PutField("channelId", channel);
                query.PutField("maxTime", end);
                return await RequestAsync(query, timeout, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _guideSlots.Release();
            }
        }

        public async Task<TaskWithTimeoutResult<HTSMessage>> RequestAsync(HTSMessage message, TimeSpan timeout, CancellationToken cancellationToken)
        {
            try
            {
                var connection = await EnsureConnectionAsync(cancellationToken).ConfigureAwait(false);
                var response = await connection.RequestAsync(message, timeout, cancellationToken).ConfigureAwait(false);
                return new TaskWithTimeoutResult<HTSMessage> { Result = response };
            }
            catch (TimeoutException)
            {
                return new TaskWithTimeoutResult<HTSMessage> { HasTimeout = true };
            }
        }

        /// <summary>
        /// Gets the HTSP version in effect for the current connection.
        /// </summary>
        /// <returns>The negotiated HTSP version.</returns>
        public int GetNegotiatedProtocolVersion()
        {
            return _htsConnection!.GetNegotiatedProtocolVersion();
        }

        public IEnumerable<ChannelInfo> BuildChannelInfos(CancellationToken cancellationToken)
        {
            return Metadata.Channels.BuildChannelInfos(cancellationToken);
        }

        public int GetPriority()
        {
            Init();
            return _priority;
        }

        public string GetProfile()
        {
            Init();
            return _profile;
        }

        public bool GetEnableSubsMaudios()
        {
            Init();
            return _enableSubsMaudios;
        }

        public bool GetForceDeinterlace()
        {
            Init();
            return _forceDeinterlace;
        }

        public IEnumerable<MyRecordingInfo> BuildDvrInfos(CancellationToken cancellationToken)
        {
            var recordings = Metadata.Recordings.BuildDvrInfos(cancellationToken);

            // Like program images, recording artwork arrives as an imagecache reference relative
            // to the web root from HTSP v34 on. Resolve it into an absolute URL Jellyfin can fetch.
            // Resolving needs the connection, so it can fail; a recording whose reference cannot
            // be resolved goes without artwork rather than taking the whole listing down.
            foreach (var recording in recordings)
            {
                try
                {
                    recording.ImageUrl = ResolveImageUrl(recording.ImageUrl);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "[TVHclient] HTSConnectionHandler.BuildDvrInfos: could not resolve the artwork of recording {RecordingId}",
                        recording.Id);
                    recording.ImageUrl = null;
                }

                recording.HasImage = !string.IsNullOrEmpty(recording.ImageUrl);
            }

            return recordings;
        }

        public IEnumerable<SeriesTimerInfo> BuildAutorecInfos(CancellationToken cancellationToken)
        {
            return Metadata.Timers.BuildAutorecInfos(cancellationToken);
        }

        public IEnumerable<TimerInfo> BuildPendingTimersInfos(CancellationToken cancellationToken)
        {
            return Metadata.Recordings.BuildPendingTimersInfos(cancellationToken);
        }

        /// <inheritdoc />
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Releases the HTSP connection held by this handler.
        /// </summary>
        /// <param name="disposing"><c>true</c> to release managed resources.</param>
        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                _htsConnection?.Dispose();
                _htsConnection = null;
                _connectionGate.Dispose();
                _guideSlots.Dispose();
            }
        }
    }
}
