using System.Text.RegularExpressions;
using AttentionMcp.Core;
using Microsoft.Toolkit.Uwp.Notifications;

namespace AttentionMcp.Host;

/// <summary>Mirrors requests into the Windows Action Center so they can be answered from there too.</summary>
public sealed partial class ToastPresenter
{
    public const string Group = "attention";
    public const string ReplyInputId = "reply";

    public void Show(AttentionRequest request, bool suppressBanner, bool canOpen)
    {
        var builder = new ToastContentBuilder()
            .AddArgument("rid", request.Id)
            .AddText(request.Title, hintMaxLines: 2)
            .AddText(Plain(request.Message))
            .AddAttributionText(request.Source)
            .AddAudio(new ToastAudio { Silent = true });

        if (canOpen && request.Kind == AttentionKind.Notify)
        {
            builder.AddButton(new ToastButton().SetContent("Open").AddArgument("action", "open"));
        }

        if (request.Kind == AttentionKind.Ask)
        {
            var slots = canOpen ? 4 : 5;
            if (request.AllowFreeText)
            {
                builder.AddInputTextBox(ReplyInputId, request.FreeTextPlaceholder ?? "Type a reply…");
                builder.AddButton(new ToastButton()
                    .SetContent("Send")
                    .SetTextBoxId(ReplyInputId)
                    .AddArgument("action", "send"));
                slots--;
            }

            foreach (var option in request.Options.OrderByDescending(request.Recommended.Contains).Take(slots))
            {
                builder.AddButton(new ToastButton()
                    .SetContent(request.Recommended.Contains(option) ? $"★ {option}" : option)
                    .AddArgument("action", "choice")
                    .AddArgument("choice", option));
            }

            if (canOpen)
            {
                builder.AddButton(new ToastButton().SetContent("Open").AddArgument("action", "open"));
            }

            if (request.Level == AttentionLevel.Urgent)
            {
                builder.SetToastScenario(ToastScenario.Reminder);
            }
        }

        try
        {
            builder.Show(toast =>
            {
                toast.Tag = request.Id;
                toast.Group = Group;
                toast.SuppressPopup = suppressBanner;
                if (request.TimeoutSeconds > 0)
                {
                    toast.ExpirationTime = request.CreatedAt.AddSeconds(request.TimeoutSeconds);
                }
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Toast failed: {ex.Message}");
        }
    }

    public void Remove(string requestId)
    {
        try
        {
            ToastNotificationManagerCompat.History.Remove(requestId, Group);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Toast removal failed: {ex.Message}");
        }
    }

    private static string Plain(string markdown)
    {
        var text = MarkupPattern().Replace(markdown, "").Trim();
        return text.Length > 300 ? text[..297] + "…" : text;
    }

    [GeneratedRegex(@"\*\*|`{1,3}|^#{1,3}\s+", RegexOptions.Multiline)]
    private static partial Regex MarkupPattern();
}
