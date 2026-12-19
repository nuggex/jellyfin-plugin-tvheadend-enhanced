using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using TVHeadEnd.HTSP;
using TVHeadEnd.TimeoutHelper;

namespace TVHeadEnd;

public class AccessTicketHandler
{
    private readonly ILogger<AccessTicketHandler> _logger;

    private readonly Func<HTSMessage, TimeSpan, CancellationToken, Task<TaskWithTimeoutResult<HTSMessage>>> _request;
    private readonly string _ticketItemType;
    private readonly TimeSpan _requestTimeout;
    private readonly int _requestRetries;
    private readonly TimeSpan _ticketLifeSpan;

    private readonly Dictionary<string, Task<Ticket>> _ticketCache = new();

    private volatile int _ticketIdSequence;

    internal AccessTicketHandler(
        ILoggerFactory loggerFactory,
        Func<HTSMessage, TimeSpan, CancellationToken, Task<TaskWithTimeoutResult<HTSMessage>>> request,
        TimeSpan requestTimeout,
        int requestRetries,
        TimeSpan ticketLifeSpan,
        TicketType ticketType)
    {
        _logger = loggerFactory.CreateLogger<AccessTicketHandler>();
        _request = request;
        _requestTimeout = requestTimeout;
        _requestRetries = requestRetries;
        _ticketLifeSpan = ticketLifeSpan;

        _ticketItemType = ticketType switch
        {
            TicketType.Channel => "channelId",
            TicketType.Recording => "dvrId",
            _ => throw new ArgumentException("undefined ticketType", nameof(ticketType))
        };
    }

    public async Task<Ticket> GetTicket(string itemId, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool startedHere = false;
            Task<Ticket> pending;
            lock (_ticketCache)
            {
                if (!_ticketCache.TryGetValue(itemId, out pending!) || pending.IsFaulted || pending.IsCanceled)
                {
                    startedHere = true;
                    pending = GetTicketRecord(itemId, null, cancellationToken);
                    _ticketCache[itemId] = pending;
                }
            }

            try
            {
                var ticket = await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
                if (ticket.Expires > DateTime.UtcNow)
                {
                    return ticket;
                }

                lock (_ticketCache)
                {
                    if (_ticketCache[itemId] == pending)
                    {
                        _ticketCache[itemId] = GetTicketRecord(itemId, ticket, cancellationToken);
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && pending.IsCanceled && !startedHere)
            {
                // The caller that started this request left. Let remaining callers share a retry.
            }
        }
    }

    internal Task<Ticket> GetProbeTicket(string itemId, CancellationToken cancellationToken)
    {
        // Do not consume the playback ticket while detecting the video format.
        return GetTicketRecord(itemId, null, cancellationToken);
    }

    private async Task<Ticket> GetTicketRecord(string itemId, Ticket? currentRecord, CancellationToken cancellation)
    {
        var response = await RequestTicket(itemId, cancellation).ConfigureAwait(false);
        var path = response.GetString("path", null);
        var ticket = response.GetString("ticket", null);

        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(ticket))
        {
            throw new InvalidOperationException("TVH returned a playback ticket without a path or ticket value");
        }

        var id = (currentRecord != null && path == currentRecord.Path && ticket == currentRecord.TicketParam)
            ? currentRecord.Id
            : $"{NextTicketId()}";

        if (id != currentRecord?.Id)
        {
            _logger.LogInformation(
                "[TVHclient] AccessTicketHandler.GetAccessTicket: New ticket (#{TicketId}) created for {ItemType}={ItemId}",
                id,
                _ticketItemType,
                itemId);
        }

        return new Ticket()
        {
            Id = id,
            Path = path,
            TicketParam = ticket,
            Expires = DateTime.UtcNow + _ticketLifeSpan,
        };
    }

    private async Task<HTSMessage> RequestTicket(string itemId, CancellationToken cancellation)
    {
        var request = new HTSMessage { Method = "getTicket" };
        request.PutField(_ticketItemType, itemId);

        for (int attempt = 1, lastAttempt = 1 + _requestRetries;
             attempt <= lastAttempt;
             attempt++)
        {
            cancellation.ThrowIfCancellationRequested();
            var result = await _request(request, _requestTimeout * attempt, cancellation).ConfigureAwait(false);

            if (!result.HasTimeout)
            {
                return result.Result;
            }
        }

        _logger.LogError("[TVHclient] AccessTicketHandler.GetAccessTicket: can't obtain playback authentication ticket from TVH because the timeout was reached");

        throw new TimeoutException("Obtaining playback authentication ticket from TVH caused a network timeout");
    }

    private int NextTicketId()
    {
        int id;
        while ((id = Interlocked.Increment(ref _ticketIdSequence)) < 0)
        {
            _ticketIdSequence = Math.Max(0, _ticketIdSequence);
        }

        return id;
    }
}
