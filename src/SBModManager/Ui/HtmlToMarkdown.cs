using System.Net;
using System.Text.RegularExpressions;

namespace SBModManager.Ui;

/// <summary>
/// Converts a Nexus mod description to Markdown. Nexus serves a mix of HTML (newer pages) and
/// BBCode (older pages), so both are handled with bounded regex timeouts to prevent ReDoS.
/// </summary>
public static class HtmlToMarkdown
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(500);
    private const RegexOptions CI = RegexOptions.IgnoreCase | RegexOptions.Compiled;
    private const RegexOptions CIS = RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled;

    private static readonly Regex TrailingSpaces = new(@"[ \t]+\n", RegexOptions.Compiled, Timeout);
    private static readonly Regex MultiNewlines = new(@"\n{3,}", RegexOptions.Compiled, Timeout);
    private static readonly Regex HtmlBr = new(@"<\s*br\s*/?\s*>", CI, Timeout);
    private static readonly Regex HtmlCloseP = new(@"</\s*p\s*>", CI, Timeout);
    private static readonly Regex HtmlOpenP = new(@"<\s*p[^>]*>", CI, Timeout);
    private static readonly Regex HtmlOpenH = new(@"<\s*h([1-4])[^>]*>", CI, Timeout);
    private static readonly Regex HtmlCloseH = new(@"</\s*h[1-4]\s*>", CI, Timeout);
    private static readonly Regex HtmlOpenLi = new(@"<\s*li[^>]*>", CI, Timeout);
    private static readonly Regex HtmlCloseLi = new(@"</\s*li\s*>", CI, Timeout);
    private static readonly Regex HtmlOpenStrong = new(@"<\s*(strong|b)\s*>", CI, Timeout);
    private static readonly Regex HtmlCloseStrong = new(@"</\s*(strong|b)\s*>", CI, Timeout);
    private static readonly Regex HtmlOpenEm = new(@"<\s*(em|i)\s*>", CI, Timeout);
    private static readonly Regex HtmlCloseEm = new(@"</\s*(em|i)\s*>", CI, Timeout);
    private static readonly Regex HtmlOpenCode = new(@"<\s*(code|pre)[^>]*>", CI, Timeout);
    private static readonly Regex HtmlCloseCode = new(@"</\s*(code|pre)\s*>", CI, Timeout);
    private static readonly Regex HtmlAnchor = new(@"<a[^>]*href\s*=\s*[""']([^""']+)[""'][^>]*>(.*?)</a>", CIS, Timeout);
    private static readonly Regex HtmlImg = new(@"<img[^>]*src\s*=\s*[""']([^""']+)[""'][^>]*>", CI, Timeout);
    private static readonly Regex HtmlAnyTag = new(@"<[^>]+>", RegexOptions.Compiled, Timeout);

    private static readonly Regex BbUrlWithText = new(@"\[url\s*=\s*[""']?([^\]""']+)[""']?\s*\](.*?)\[/url\]", CIS, Timeout);
    private static readonly Regex BbUrl = new(@"\[url\](.*?)\[/url\]", CIS, Timeout);
    private static readonly Regex BbBold = new(@"\[b\](.*?)\[/b\]", CIS, Timeout);
    private static readonly Regex BbItalic = new(@"\[i\](.*?)\[/i\]", CIS, Timeout);
    private static readonly Regex BbUnderline = new(@"\[u\](.*?)\[/u\]", CIS, Timeout);
    private static readonly Regex BbStrike = new(@"\[s\](.*?)\[/s\]", CIS, Timeout);
    private static readonly Regex BbOpenList = new(@"\[list[^\]]*\]", CI, Timeout);
    private static readonly Regex BbCloseList = new(@"\[/list\]", CI, Timeout);
    private static readonly Regex BbItem = new(@"\[\*\]", CI, Timeout);
    private static readonly Regex BbQuote = new(@"\[quote(?:=[^\]]*)?\](.*?)\[/quote\]", CIS, Timeout);
    private static readonly Regex BbHeading = new(@"\[h([1-6])\](.*?)\[/h\1\]", CIS, Timeout);
    private static readonly Regex BbCode = new(@"\[code\](.*?)\[/code\]", CIS, Timeout);
    private static readonly Regex BbImg = new(@"\[img\](.*?)\[/img\]", CIS, Timeout);
    private static readonly Regex BbMisc = new(@"\[/?(size|color|font|center|left|right|spoiler|hr|background)[^\]]*\]", CI, Timeout);
    private static readonly Regex BbRemaining = new(@"\[/?(b|i|u|s|list|url|quote|code|img)[^\]]*\]", CI, Timeout);
    private static readonly Regex AnyBbTag = new(@"\[[^\]]*\]", RegexOptions.Compiled, Timeout);

    public static string Convert(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";

        try
        {
            var text = ConvertHtml(html);
            text = ConvertBbCode(text);
            text = WebUtility.HtmlDecode(text);
            text = TrailingSpaces.Replace(text, "\n");
            text = MultiNewlines.Replace(text, "\n\n");
            return text.Trim();
        }
        catch (RegexMatchTimeoutException)
        {
            return WebUtility.HtmlDecode(html).Trim();
        }
    }

    private static string ConvertHtml(string html)
    {
        var text = html;
        text = HtmlBr.Replace(text, "\n");
        text = HtmlCloseP.Replace(text, "\n\n");
        text = HtmlOpenP.Replace(text, "");
        text = HtmlOpenH.Replace(text, m =>
            "\n" + new string('#', int.TryParse(m.Groups[1].Value, out var lvl) ? Math.Clamp(lvl, 1, 4) : 2) + " ");
        text = HtmlCloseH.Replace(text, "\n");
        text = HtmlOpenLi.Replace(text, "\n- ");
        text = HtmlCloseLi.Replace(text, "");
        text = HtmlOpenStrong.Replace(text, "**");
        text = HtmlCloseStrong.Replace(text, "**");
        text = HtmlOpenEm.Replace(text, "*");
        text = HtmlCloseEm.Replace(text, "*");
        text = HtmlOpenCode.Replace(text, "`");
        text = HtmlCloseCode.Replace(text, "`");
        text = HtmlAnchor.Replace(text, m => $"[{StripTags(m.Groups[2].Value)}]({m.Groups[1].Value})");
        text = HtmlImg.Replace(text, m => "\n![](" + m.Groups[1].Value + ")\n");
        text = HtmlAnyTag.Replace(text, "");
        return text;
    }

    private static string ConvertBbCode(string text)
    {
        var value = text;
        value = BbUrlWithText.Replace(value, m => $"[{StripBbTags(m.Groups[2].Value).Trim()}]({m.Groups[1].Value.Trim()})");
        value = BbUrl.Replace(value, m => $"[{m.Groups[1].Value.Trim()}]({m.Groups[1].Value.Trim()})");
        value = BbBold.Replace(value, "**$1**");
        value = BbItalic.Replace(value, "*$1*");
        value = BbUnderline.Replace(value, "$1");
        value = BbStrike.Replace(value, "$1");
        value = BbOpenList.Replace(value, "\n");
        value = BbCloseList.Replace(value, "\n");
        value = BbItem.Replace(value, "\n- ");
        value = BbQuote.Replace(value, m => "\n> " + m.Groups[1].Value.Replace("\n", "\n> ") + "\n");
        value = BbHeading.Replace(value, m =>
        {
            var level = int.TryParse(m.Groups[1].Value, out var parsed) ? Math.Clamp(parsed, 1, 4) : 2;
            return "\n" + new string('#', level) + " " + m.Groups[2].Value + "\n";
        });
        value = BbCode.Replace(value, "`$1`");
        value = BbImg.Replace(value, m => "\n![](" + m.Groups[1].Value.Trim() + ")\n");
        value = BbMisc.Replace(value, "");
        value = BbRemaining.Replace(value, "");
        return value;
    }

    private static string StripBbTags(string value) => AnyBbTag.Replace(value, "");

    private static string StripTags(string value) => HtmlAnyTag.Replace(value, "").Trim();
}
