using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;

namespace Report.Web.Services;

/// <summary>Renders only the documented News.md subset. Raw HTML is always text.</summary>
public static class NewsMarkdownRenderer
{
    private static readonly Regex Heading = new(@"^(#{1,3})\s+(.+)$", RegexOptions.Compiled);
    private static readonly Regex Ordered = new(@"^\d+\.\s+(.+)$", RegexOptions.Compiled);
    private static readonly string[] Callouts = ["info", "success", "warning", "error"];

    public static string Render(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var result = new StringBuilder();
        RenderBlocks(lines, 0, lines.Length, result, allowCallouts: true);
        return result.ToString();
    }

    private static void RenderBlocks(string[] lines, int start, int end, StringBuilder result, bool allowCallouts)
    {
        var index = start;
        while (index < end)
        {
            var line = lines[index].Trim();
            if (line.Length == 0) { index++; continue; }

            if (allowCallouts && line.StartsWith(":::", StringComparison.Ordinal)
                && Callouts.Contains(line[3..], StringComparer.Ordinal))
            {
                var close = index + 1;
                while (close < end && lines[close].Trim() != ":::") close++;
                if (close < end)
                {
                    result.Append("<aside class=\"news-callout news-callout-").Append(line[3..])
                        .Append("\" role=\"note\">");
                    RenderBlocks(lines, index + 1, close, result, allowCallouts: false);
                    result.Append("</aside>");
                    index = close + 1;
                    continue;
                }
            }

            var heading = Heading.Match(line);
            if (heading.Success)
            {
                var level = heading.Groups[1].Length + 2; // The page already contains h1 and h2.
                result.Append("<h").Append(level).Append('>');
                AppendInline(result, heading.Groups[2].Value);
                result.Append("</h").Append(level).Append('>');
                index++;
                continue;
            }

            if (TryList(line, out var ordered, out _))
            {
                result.Append(ordered ? "<ol>" : "<ul>");
                do
                {
                    TryList(lines[index].Trim(), out _, out var item);
                    result.Append("<li>");
                    AppendInline(result, item);
                    result.Append("</li>");
                    index++;
                } while (index < end && TryList(lines[index].Trim(), out var nextOrdered, out _) && nextOrdered == ordered);
                result.Append(ordered ? "</ol>" : "</ul>");
                continue;
            }

            result.Append("<p>");
            AppendInline(result, line);
            index++;
            while (index < end && lines[index].Trim().Length > 0 && !StartsBlock(lines[index].Trim(), allowCallouts))
            {
                result.Append(' ');
                AppendInline(result, lines[index].Trim());
                index++;
            }
            result.Append("</p>");
        }
    }

    private static bool StartsBlock(string line, bool allowCallouts) => Heading.IsMatch(line)
        || TryList(line, out _, out _)
        || (allowCallouts && line.StartsWith(":::", StringComparison.Ordinal)
            && Callouts.Contains(line[3..], StringComparer.Ordinal));

    private static bool TryList(string line, out bool ordered, out string item)
    {
        ordered = false;
        item = "";
        if (line.StartsWith("- ", StringComparison.Ordinal)) { item = line[2..]; return true; }
        var match = Ordered.Match(line);
        if (!match.Success) return false;
        ordered = true;
        item = match.Groups[1].Value;
        return true;
    }

    private static void AppendInline(StringBuilder result, string text)
    {
        for (var index = 0; index < text.Length;)
        {
            if (text.AsSpan(index).StartsWith("**", StringComparison.Ordinal))
            {
                var close = text.IndexOf("**", index + 2, StringComparison.Ordinal);
                if (close > index + 2)
                {
                    result.Append("<strong>").Append(HtmlEncoder.Default.Encode(text[(index + 2)..close])).Append("</strong>");
                    index = close + 2;
                    continue;
                }
            }
            if (text[index] == '[')
            {
                var labelEnd = text.IndexOf("](", index + 1, StringComparison.Ordinal);
                var urlEnd = labelEnd < 0 ? -1 : text.IndexOf(')', labelEnd + 2);
                if (labelEnd > index + 1 && urlEnd > labelEnd + 2)
                {
                    var url = text[(labelEnd + 2)..urlEnd];
                    if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
                        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
                        && !url.Any(char.IsControl))
                    {
                        result.Append("<a href=\"").Append(HtmlEncoder.Default.Encode(url))
                            .Append("\" rel=\"noopener noreferrer\">")
                            .Append(HtmlEncoder.Default.Encode(text[(index + 1)..labelEnd])).Append("</a>");
                        index = urlEnd + 1;
                        continue;
                    }
                }
            }
            result.Append(HtmlEncoder.Default.Encode(text[index].ToString()));
            index++;
        }
    }
}
