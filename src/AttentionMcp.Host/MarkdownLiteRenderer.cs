using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace AttentionMcp.Host;

/// <summary>
/// Renders a small markdown subset: headings, bullets, fenced code, paragraphs,
/// **bold**, *italic*, `code` and [links](https://...).
/// </summary>
public sealed partial class MarkdownLiteRenderer
{
    private static readonly FontFamily Monospace = new("Cascadia Mono, Consolas");
    private static readonly Brush CodeBackground = new SolidColorBrush(Color.FromArgb(0x40, 0x6E, 0x76, 0x81));

    public IEnumerable<UIElement> Render(string markdown, Brush foreground)
    {
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var paragraph = new List<string>();

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                foreach (var element in Flush(paragraph, foreground)) yield return element;
                var code = new List<string>();
                for (i++; i < lines.Length && !lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal); i++)
                {
                    code.Add(lines[i]);
                }

                yield return CodeBlock(string.Join("\n", code), foreground);
            }
            else if (string.IsNullOrWhiteSpace(line))
            {
                foreach (var element in Flush(paragraph, foreground)) yield return element;
            }
            else if (HeadingPattern().Match(trimmed) is { Success: true } heading)
            {
                foreach (var element in Flush(paragraph, foreground)) yield return element;
                var block = TextBlock(heading.Groups[2].Value, foreground);
                block.FontWeight = FontWeights.SemiBold;
                block.FontSize = heading.Groups[1].Length == 1 ? 15 : 14;
                yield return block;
            }
            else if (BulletPattern().Match(line) is { Success: true } bullet)
            {
                foreach (var element in Flush(paragraph, foreground)) yield return element;
                yield return Bullet(bullet, foreground);
            }
            else
            {
                paragraph.Add(line);
            }
        }

        foreach (var element in Flush(paragraph, foreground)) yield return element;
    }

    private IEnumerable<UIElement> Flush(List<string> paragraph, Brush foreground)
    {
        if (paragraph.Count == 0)
        {
            yield break;
        }

        var block = TextBlock(string.Join("\n", paragraph), foreground);
        paragraph.Clear();
        yield return block;
    }

    private UIElement Bullet(Match bullet, Brush foreground)
    {
        var indent = bullet.Groups[1].Value.Length;
        var marker = bullet.Groups[2].Value;
        var panel = new DockPanel { Margin = new Thickness(8 + indent * 6, 0, 0, 3) };
        var glyph = new TextBlock
        {
            Text = char.IsDigit(marker[0]) ? marker : "•",
            Foreground = foreground,
            Margin = new Thickness(0, 0, 6, 0),
            MinWidth = 10,
        };
        DockPanel.SetDock(glyph, Dock.Left);
        panel.Children.Add(glyph);
        var text = TextBlock(bullet.Groups[3].Value, foreground);
        text.Margin = new Thickness(0);
        panel.Children.Add(text);
        return panel;
    }

    private static UIElement CodeBlock(string code, Brush foreground) => new Border
    {
        Background = CodeBackground,
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(8, 6, 8, 6),
        Margin = new Thickness(0, 2, 0, 6),
        Child = new TextBlock
        {
            Text = code,
            FontFamily = Monospace,
            FontSize = 12,
            Foreground = foreground,
            TextWrapping = TextWrapping.Wrap,
        },
    };

    private TextBlock TextBlock(string text, Brush foreground)
    {
        var block = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Foreground = foreground,
            Margin = new Thickness(0, 0, 0, 6),
            FontSize = 13,
            LineHeight = 19,
        };
        AddInlines(block.Inlines, text);
        return block;
    }

    private void AddInlines(InlineCollection inlines, string text)
    {
        var position = 0;
        foreach (Match match in InlinePattern().Matches(text))
        {
            AddPlain(inlines, text[position..match.Index]);
            if (match.Groups["bold"].Success)
            {
                inlines.Add(new Bold(new Run(match.Groups["bold"].Value)));
            }
            else if (match.Groups["code"].Success)
            {
                inlines.Add(new Run(match.Groups["code"].Value) { FontFamily = Monospace, Background = CodeBackground });
            }
            else if (match.Groups["italic"].Success)
            {
                inlines.Add(new Italic(new Run(match.Groups["italic"].Value)));
            }
            else if (match.Groups["label"].Success)
            {
                inlines.Add(Link(match.Groups["label"].Value, match.Groups["url"].Value));
            }
            else
            {
                inlines.Add(Link(match.Value, match.Value));
            }

            position = match.Index + match.Length;
        }

        AddPlain(inlines, text[position..]);
    }

    private static void AddPlain(InlineCollection inlines, string text)
    {
        var parts = text.Split('\n');
        for (var i = 0; i < parts.Length; i++)
        {
            if (i > 0)
            {
                inlines.Add(new LineBreak());
            }

            if (parts[i].Length > 0)
            {
                inlines.Add(new Run(parts[i]));
            }
        }
    }

    private static Inline Link(string label, string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            return new Run(label);
        }

        var link = new Hyperlink(new Run(label))
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0x58, 0xA6, 0xFF)),
            NavigateUri = uri,
            ToolTip = uri.AbsoluteUri,
        };
        link.RequestNavigate += (_, e) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
            }

            e.Handled = true;
        };

        if (string.Equals(label, url, StringComparison.Ordinal))
        {
            return link;
        }

        // Agent text is untrusted: always show where a labelled link really goes.
        var span = new Span(link);
        span.Inlines.Add(new Run($" ({uri.Host})") { Foreground = Brushes.Gray, FontSize = 11 });
        return span;
    }

    [GeneratedRegex(@"^(#{1,3})\s+(.*)$")]
    private static partial Regex HeadingPattern();

    [GeneratedRegex(@"^(\s*)([-*+]|\d+\.)\s+(.*)$")]
    private static partial Regex BulletPattern();

    [GeneratedRegex(@"\*\*(?<bold>.+?)\*\*|`(?<code>[^`]+)`|(?<![\w*])\*(?<italic>[^*\s][^*]*?)\*(?![\w*])|\[(?<label>[^\]]+)\]\((?<url>https?://[^)\s]+)\)|https?://[^\s)]+")]
    private static partial Regex InlinePattern();
}
