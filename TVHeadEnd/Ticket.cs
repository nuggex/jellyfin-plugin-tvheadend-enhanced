using System;

namespace TVHeadEnd;

/// <summary>
/// A TVHeadend playback authentication ticket.
/// </summary>
public record Ticket
{
    /// <summary>
    /// Gets the plugin-local identifier of this ticket.
    /// </summary>
    public required string Id { get; init; }

    /// <summary>
    /// Gets the stream path the ticket was issued for.
    /// </summary>
    public required string Path { get; init; }

    /// <summary>
    /// Gets the ticket value to pass to TVHeadend as the 'ticket' query parameter.
    /// </summary>
    public required string TicketParam { get; init; }

    /// <summary>
    /// Gets the UTC time at which this ticket has to be revalidated.
    /// </summary>
    public required DateTime Expires { get; init; }

    internal string GetUrl(Uri endpoint)
    {
        // Never allow an HTSP response to redirect a bearer ticket to another authority.
        if (!Path.StartsWith('/') || Path.StartsWith("//", StringComparison.Ordinal)
            || Path.IndexOfAny(['?', '#', '\\']) >= 0
            || !Uri.TryCreate(endpoint, Path[1..], out var resource)
            || !endpoint.IsBaseOf(resource) || resource.UserInfo.Length != 0)
        {
            throw new InvalidOperationException("Invalid TVHeadend playback path");
        }

        return resource.AbsoluteUri + "?ticket=" + Uri.EscapeDataString(TicketParam);
    }

    /// <inheritdoc />
    public override string ToString() => $"TVHeadend ticket #{Id}";
}
