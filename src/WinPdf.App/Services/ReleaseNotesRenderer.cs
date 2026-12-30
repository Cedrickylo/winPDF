using System.Text.RegularExpressions;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace WinPdf.App.Services;

/// <summary>
/// Renders GitHub Release Markdown notes into native WinUI 3 text controls with theme-aware brushes.
/// </summary>
public static partial class ReleaseNotesRenderer
{
    [GeneratedRegex(@"(\*\*[^*]+\*\*|`[^`]+`)")]
    private static partial Regex InlineTokenRegex();

    [GeneratedRegex(@"^\s*\d+\.\s+(.*)$")]
    private static partial Regex OrderedListRegex();

    [GeneratedRegex(@"^\s*[-*•]\s+(.*)$")]
    private static partial Regex BulletListRegex();

    public static UIElement BuildReleaseNotesContent(string? markdown, bool compact = false)
    {
        var panel = new StackPanel
        {
            Spacing = compact ? 4 : 6
        };

        var text = string.IsNullOrWhiteSpace(markdown)
            ? "Bug fixes and performance improvements."
            : markdown.Replace("\r\n", "\n").Trim();

        var lines = text.Split('\n');
        var bodyFontSize = compact ? 12.0 : 13.0;
        var headingFontSize = compact ? 12.5 : 14.0;
        var maxBlocks = compact ? 8 : int.MaxValue;
        var blockCount = 0;

        foreach (var rawLine in lines)
        {
            if (blockCount >= maxBlocks)
                break;

            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line))
                continue;

            // Skip horizontal rules and markdown table separators
            if (line is "---" or "***" or "___" || (line.StartsWith('|') && line.EndsWith('|')))
                continue;

            if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                var heading = CreateHeading(line[4..].Trim(), compact ? 12.0 : 13.5, isFirst: blockCount == 0, compact);
                panel.Children.Add(heading);
                blockCount++;
                continue;
            }

            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                var heading = CreateHeading(line[3..].Trim(), headingFontSize, isFirst: blockCount == 0, compact);
                panel.Children.Add(heading);
                blockCount++;
                continue;
            }

            if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                var heading = CreateHeading(line[2..].Trim(), headingFontSize + 1.0, isFirst: blockCount == 0, compact);
                panel.Children.Add(heading);
                blockCount++;
                continue;
            }

            var bulletMatch = BulletListRegex().Match(line);
            if (bulletMatch.Success)
            {
                panel.Children.Add(CreateListRow("•", bulletMatch.Groups[1].Value.Trim(), bodyFontSize));
                blockCount++;
                continue;
            }

            var orderedMatch = OrderedListRegex().Match(line);
            if (orderedMatch.Success)
            {
                var dotIdx = line.IndexOf('.');
                var marker = dotIdx > 0 ? line[..(dotIdx + 1)] : "•";
                panel.Children.Add(CreateListRow(marker, orderedMatch.Groups[1].Value.Trim(), bodyFontSize));
                blockCount++;
                continue;
            }

            var paragraph = new TextBlock
            {
                FontSize = bodyFontSize,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = compact ? 17 : 20,
                IsTextSelectionEnabled = !compact
            };
            AppendFormattedInlines(paragraph.Inlines, line, bodyFontSize);
            panel.Children.Add(paragraph);
            blockCount++;
        }

        if (panel.Children.Count == 0)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "Bug fixes and performance improvements.",
                FontSize = bodyFontSize,
                TextWrapping = TextWrapping.Wrap
            });
        }

        return panel;
    }

    private static TextBlock CreateHeading(string text, double fontSize, bool isFirst, bool compact)
    {
        var tb = new TextBlock
        {
            FontSize = fontSize,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, isFirst ? 0 : (compact ? 4 : 6), 0, compact ? 0 : 2)
        };
        AppendFormattedInlines(tb.Inlines, text, fontSize);
        return tb;
    }

    private static Grid CreateListRow(string marker, string itemText, double fontSize)
    {
        var grid = new Grid
        {
            ColumnSpacing = 8
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var markerTb = new TextBlock
        {
            Text = marker,
            FontSize = fontSize,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Foreground = GetThemeBrush("TextFillColorSecondaryBrush")
        };
        Grid.SetColumn(markerTb, 0);
        grid.Children.Add(markerTb);

        var contentTb = new TextBlock
        {
            FontSize = fontSize,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = fontSize + 6
        };
        AppendFormattedInlines(contentTb.Inlines, itemText, fontSize);
        Grid.SetColumn(contentTb, 1);
        grid.Children.Add(contentTb);

        return grid;
    }

    private static void AppendFormattedInlines(InlineCollection inlines, string text, double baseFontSize)
    {
        var lastIndex = 0;
        foreach (Match m in InlineTokenRegex().Matches(text))
        {
            if (m.Index > lastIndex)
            {
                inlines.Add(new Run { Text = StripMarkdownLinks(text[lastIndex..m.Index]) });
            }

            var token = m.Value;
            if (token.StartsWith("**", StringComparison.Ordinal) && token.EndsWith("**", StringComparison.Ordinal) && token.Length > 4)
            {
                inlines.Add(new Run
                {
                    Text = StripMarkdownLinks(token[2..^2]),
                    FontWeight = FontWeights.SemiBold
                });
            }
            else if (token.StartsWith('`') && token.EndsWith('`') && token.Length > 2)
            {
                inlines.Add(new Run
                {
                    Text = token[1..^1],
                    FontFamily = new FontFamily("Consolas"),
                    FontSize = Math.Max(10.5, baseFontSize - 0.5)
                });
            }
            else
            {
                inlines.Add(new Run { Text = token });
            }

            lastIndex = m.Index + m.Length;
        }

        if (lastIndex < text.Length)
        {
            inlines.Add(new Run { Text = StripMarkdownLinks(text[lastIndex..]) });
        }
    }

    private static string StripMarkdownLinks(string input)
    {
        // Convert [label](https://...) to clean "label" so raw URLs don't clutter release notes.
        return Regex.Replace(input, @"\[([^\]]+)\]\((https?://[^)]+)\)", "$1");
    }

    private static Brush? GetThemeBrush(string key)
    {
        if (Application.Current.Resources.TryGetValue(key, out var val) && val is Brush brush)
            return brush;
        return null;
    }
}
