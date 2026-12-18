using System.Diagnostics;

namespace AttentionMcp.Core.Hub;

/// <summary>
/// Keeps the local store in step with the hub: stream events add and close mirrored requests, and answers given on this PC
/// go to the hub. A mirrored request closes here only when the hub says so, since another surface may answer first.
/// </summary>
public sealed class HubMirror : IDisposable
{
    private readonly AttentionRequestStore _store;
    private readonly HubClient _client;
    private readonly string _machine;

    /// <summary>After a restart, unread notifications older than this come back quietly instead of popping up again.</summary>
    public static readonly TimeSpan RepopWindow = TimeSpan.FromHours(24);

    private readonly TimeProvider _time;

    public HubMirror(AttentionRequestStore store, HubClient client, string machine, TimeProvider? time = null)
    {
        _store = store;
        _client = client;
        _machine = machine;
        _time = time ?? TimeProvider.System;
        _store.RemoteAnswered += OnRemoteAnswered;
    }

    /// <summary>Another surface answered first; the item carries the winning answer.</summary>
    public event EventHandler<HubItem>? AnsweredElsewhere;

    /// <summary>An answer given here didn't reach the hub; the request is still pending.</summary>
    public event EventHandler<RemoteAnswerFailure>? AnswerFailed;

    public void Dispose() => _store.RemoteAnswered -= OnRemoteAnswered;

    public void Apply(HubEvent hubEvent)
    {
        switch (hubEvent.Type)
        {
            case HubEventType.Snapshot:
                // The snapshot holds the pending items plus those closed in the last few minutes, with their outcome.
                var known = hubEvent.Items.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
                foreach (var stale in _store.List(pendingOnly: true).Where(r => r.Request.Remote && !known.Contains(r.Request.Id)))
                {
                    // Closed on the hub too long ago to be in the snapshot; the outcome is unknown here.
                    _store.ResolveRemote(stale.Request.Id, AttentionStatus.Cancelled, null, "Closed on another surface while this PC was offline.", "hub");
                }

                foreach (var item in hubEvent.Items)
                {
                    if (item.Status == AttentionStatus.Pending)
                    {
                        Add(item);
                    }
                    else
                    {
                        Close(item);
                    }
                }

                break;

            case HubEventType.Created or HubEventType.Updated:
                foreach (var item in hubEvent.Items)
                {
                    if (item.Status == AttentionStatus.Pending)
                    {
                        Add(item);
                    }
                    else
                    {
                        Close(item);
                    }
                }

                break;

            case HubEventType.Closed:
                foreach (var item in hubEvent.Items)
                {
                    Close(item);
                }

                break;
        }
    }

    /// <summary>The local request for a hub item. Open is offered only on the PC the agent runs on.</summary>
    public AttentionRequest ToRequest(HubItem item)
    {
        var here = string.Equals(item.Client.Machine, _machine, StringComparison.OrdinalIgnoreCase);
        var source = string.IsNullOrEmpty(item.Client.Machine) || here ? item.Source : $"{item.Source} · {item.Client.Machine}";
        var attract = item.Kind == HubItemKind.Attract;

        return new AttentionRequest
        {
            Id = item.Id,
            Remote = true,
            Kind = item.Kind == HubItemKind.Notify ? AttentionKind.Notify : AttentionKind.Ask,
            Title = item.Title,
            Message = item.Message,
            Level = attract ? AttentionLevel.Urgent : item.Level,
            Persistent = attract,
            Options = item.Options,
            Recommended = item.Recommended,
            OptionReasons = item.OptionReasons,
            AllowFreeText = item.AllowFreeText,
            DefaultOption = item.DefaultOption,
            TimeoutSeconds = item.TimeoutSeconds,
            Source = source,
            Session = item.Client.McpSession ?? "",
            CreatedAt = item.CreatedAt,
            Origin = MailTargetOrigin(item) ?? OriginOf(item, here),
        };
    }

    /// <summary>
    /// The hub's reminder for unread agent mail (source "agent mail") opens the session the mail is for: its claude:// link
    /// when that session runs on this PC, claude.ai's session list when it runs elsewhere. The address is read from the body
    /// ("To &lt;address&gt;, from …"); the title may show the session's readable name instead. Older hubs put the address in
    /// the title ("Unread message for &lt;key&gt;").
    /// </summary>
    private AttentionOrigin? MailTargetOrigin(HubItem item)
    {
        const string titlePrefix = "Unread message for ";
        const string bodyPrefix = "To ";
        if (item.Source != "agent mail" || !item.Title.StartsWith(titlePrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var body = item.Message ?? "";
        var comma = body.IndexOf(',', StringComparison.Ordinal);
        var target = body.StartsWith(bodyPrefix, StringComparison.Ordinal) && comma > bodyPrefix.Length
            ? body[bodyPrefix.Length..comma].Trim()
            : item.Title[titlePrefix.Length..].Trim();
        var slash = target.IndexOf('/', StringComparison.Ordinal);
        if (slash <= 0 || !target[(slash + 1)..].StartsWith("local_", StringComparison.Ordinal))
        {
            return null;
        }

        var link = "claude://code/continue?session=" + target[(slash + 1)..];
        if (!SessionLinks.IsAllowed(link))
        {
            return null;
        }

        return string.Equals(target[..slash], _machine, StringComparison.OrdinalIgnoreCase)
            ? new AttentionOrigin { Agent = "Claude Code", SessionLink = link }
            : new AttentionOrigin { Agent = "Claude Code", WebLink = SessionLinks.ClaudeWeb };
    }

    /// <summary>
    /// On the agent's own PC, its claude:// session link. On another PC, a Claude Code item (it sent a claude:// link, or its
    /// client is Claude) gets claude.ai's session list, where its Remote Control session can be picked.
    /// </summary>
    private static AttentionOrigin? OriginOf(HubItem item, bool here)
    {
        var agent = OriginProvider.Friendly(item.Client.Name ?? "agent");
        if (here)
        {
            return SessionLinks.IsAllowed(item.Client.AgentLink) ? new AttentionOrigin { Agent = agent, SessionLink = item.Client.AgentLink } : null;
        }

        var claude = SessionLinks.IsAllowed(item.Client.AgentLink) || (item.Client.Name?.Contains("claude", StringComparison.OrdinalIgnoreCase) ?? false);
        return claude ? new AttentionOrigin { Agent = agent, WebLink = SessionLinks.ClaudeWeb } : null;
    }

    /// <summary>Sends a local answer; the hub's reply (or its <c>closed</c> event, whichever comes first) closes the request here.</summary>
    public async Task AnswerAsync(RemoteAnswer answer, CancellationToken cancellationToken)
    {
        var request = answer.Record.Request;
        var index = answer.Choice is null ? -1 : IndexOf(request.Options, answer.Choice);
        var body = new HubAnswer
        {
            ChoiceIndex = index >= 0 ? index : null,
            Text = answer.Text,
            Channel = answer.Channel == "toast" ? "toast" : "popup",
            RespondedOn = _machine,
        };

        HubAnswerResult result;
        try
        {
            result = await _client.AnswerAsync(request.Id, body, cancellationToken).ConfigureAwait(false);
        }
        catch (HubException ex)
        {
            // Tolerable: the request stays pending here and on the hub; the UI offers it again.
            Trace.TraceWarning($"Hub answer for {request.Id} failed: {ex}");
            AnswerFailed?.Invoke(this, new RemoteAnswerFailure(answer, ex));
            return;
        }

        Close(result.Item);
        if (!result.Won)
        {
            AnsweredElsewhere?.Invoke(this, result.Item);
        }
    }

    /// <summary>"telegram", "popup on WORK-PC", "timeout"… for history and the answered-elsewhere notice.</summary>
    public static string Where(HubItem item) =>
        item.RespondedOn is { Length: > 0 } machine ? $"{item.Channel ?? "hub"} on {machine}" : item.Channel ?? "hub";

    private void Add(HubItem item)
    {
        if (_store.Get(item.Id) is not null)
        {
            return;
        }

        var request = ToRequest(item);
        if (request.Kind == AttentionKind.Notify && _store.WasPendingBeforeRestart(item.Id) && item.CreatedAt < _time.GetUtcNow() - RepopWindow)
        {
            // Unread for over a day: back in the tray as unread, without popping up, toasting or sounding again.
            // Newer unread notifications pop up again, and open questions always do: they still need an answer.
            request = request with { Popup = false, Toast = false, Sound = false };
        }

        _store.Submit(request);
    }

    private void Close(HubItem item)
    {
        if (item.Status != AttentionStatus.Pending)
        {
            _store.ResolveRemote(item.Id, item.Status, item.Choice, item.Text, Where(item));
        }
    }

    private void OnRemoteAnswered(object? sender, RemoteAnswer answer) =>
        _ = AnswerAsync(answer, CancellationToken.None);

    private static int IndexOf(IReadOnlyList<string> options, string choice)
    {
        for (var i = 0; i < options.Count; i++)
        {
            if (string.Equals(options[i], choice, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }
}

public sealed record RemoteAnswerFailure(RemoteAnswer Answer, HubException Error);
