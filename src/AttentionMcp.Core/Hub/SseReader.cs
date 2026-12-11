using System.Text;

namespace AttentionMcp.Core.Hub;

/// <summary>One server-sent event: its id (if the event set one), type and data lines joined by newlines.</summary>
public sealed record SseMessage(string? Id, string Event, string Data);

/// <summary>Parses a text/event-stream (WHATWG server-sent events) into messages; comments such as keepalives are skipped.</summary>
public sealed class SseReader
{
    public async IAsyncEnumerable<SseMessage> ReadAsync(
        TextReader reader,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? id = null;
        var type = "";
        var data = new StringBuilder();
        var hasData = false;

        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (line.Length == 0)
            {
                if (hasData)
                {
                    yield return new SseMessage(id, type.Length == 0 ? "message" : type, data.ToString());
                }

                type = "";
                data.Clear();
                hasData = false;
                continue;
            }

            if (line[0] == ':')
            {
                continue;
            }

            var colon = line.IndexOf(':');
            var field = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? "" : line[(colon + 1)..];
            if (value.StartsWith(' '))
            {
                value = value[1..];
            }

            switch (field)
            {
                case "id" when !value.Contains('\0'):
                    id = value;
                    break;
                case "event":
                    type = value;
                    break;
                case "data":
                    if (hasData)
                    {
                        data.Append('\n');
                    }

                    data.Append(value);
                    hasData = true;
                    break;
            }
        }
    }
}
