using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace SBModManager.Services;

/// <summary>
/// Free machine translation via MyMemory (no API key, rate limited). Text is split into
/// UTF-8 byte-bounded chunks because the endpoint enforces a 500-byte limit.
/// </summary>
public static class TranslationService
{
    private static HttpClient Http => HttpClients.General;

    /// <summary>Flatten Markdown to readable plain text before machine translation.</summary>
    public static string StripMarkdown(string markdown)
    {
        var lines = new List<string>();
        var inCode = false;
        foreach (var raw in markdown.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inCode = !inCode;
                continue;
            }
            if (inCode)
            {
                lines.Add(line);
                continue;
            }
            if (line.Length == 0)
            {
                lines.Add("");
                continue;
            }

            line = System.Text.RegularExpressions.Regex.Replace(line, @"^#{1,6}\s*", "");
            line = System.Text.RegularExpressions.Regex.Replace(line, @"^\s*[-*+]\s+", "• ");
            line = System.Text.RegularExpressions.Regex.Replace(line, @"^\s*>\s?", "");
            line = System.Text.RegularExpressions.Regex.Replace(line, @"\[([^\]]+)\]\([^)]+\)", "$1");
            line = System.Text.RegularExpressions.Regex.Replace(line, @"\*\*(.+?)\*\*", "$1");
            line = System.Text.RegularExpressions.Regex.Replace(line, @"\*([^*\n]+)\*", "$1");
            line = line.Replace("__", "").Replace("`", "");
            lines.Add(line);
        }

        return System.Text.RegularExpressions.Regex.Replace(
            string.Join("\n", lines), "\n{3,}", "\n\n").Trim();
    }

    /// <summary>True when the text is mostly Chinese (then translate the other way).</summary>
    public static bool LooksChinese(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var cjk = 0;
        var letters = 0;
        foreach (var c in text)
        {
            if (c >= '\u4e00' && c <= '\u9fff') cjk++;
            if (char.IsLetter(c)) letters++;
        }
        return letters > 0 && cjk * 100 / letters >= 20;
    }

    public static async Task<string?> TranslateAsync(string text, string from = "en", string to = "zh-CN",
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var chunks = Split(text);
        var results = new List<string>();
        foreach (var chunk in chunks)
        {
            var translated = await TranslateChunkAsync(chunk, from, to, ct).ConfigureAwait(false);
            if (translated is null)
            {
                return null;
            }
            results.Add(translated);
        }

        return string.Join("\n", results);
    }

    private static async Task<string?> TranslateChunkAsync(string text, string from, string to,
        CancellationToken ct)
    {
        try
        {
            var url = "https://api.mymemory.translated.net/get?q=" + Uri.EscapeDataString(text) +
                      $"&langpair={Uri.EscapeDataString(from)}|{Uri.EscapeDataString(to)}";
            using var response = await Http.GetAsync(url, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("responseStatus", out var status))
            {
                var ok = (status.ValueKind == JsonValueKind.Number && status.TryGetInt32(out var code) && code == 200) ||
                         (status.ValueKind == JsonValueKind.String && status.GetString() == "200");
                if (!ok) return null;
            }
            if (doc.RootElement.TryGetProperty("quotaFinished", out var qf) && qf.ValueKind == JsonValueKind.True)
            {
                return null;
            }
            if (!doc.RootElement.TryGetProperty("responseData", out var data) ||
                data.ValueKind != JsonValueKind.Object ||
                !data.TryGetProperty("translatedText", out var translated) ||
                translated.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            var value = translated.GetString() ?? "";
            if (value.Contains("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase) ||
                value.Contains("QUERY LENGTH LIMIT EXCEEDED", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            return value;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warn("翻译失败: " + ex.Message);
            return null;
        }
    }

    internal static List<string> Split(string text)
    {
        const int maxBytes = 450;
        var chunks = new List<string>();
        var current = new StringBuilder();
        var currentBytes = 0;

        foreach (var sentence in text.Replace("\r\n", "\n").Split('\n'))
        {
            var lineBytes = Encoding.UTF8.GetByteCount(sentence) + 1;
            if (lineBytes > maxBytes)
            {
                // Flush buffered short lines BEFORE splitting this long line so paragraph order is preserved.
                if (current.Length > 0)
                {
                    chunks.Add(current.ToString());
                    current.Clear();
                    currentBytes = 0;
                }
                foreach (var part in SplitByUtf8Bytes(sentence, maxBytes))
                {
                    chunks.Add(part);
                }
                continue;
            }

            if (currentBytes + lineBytes > maxBytes && current.Length > 0)
            {
                chunks.Add(current.ToString());
                current.Clear();
                currentBytes = 0;
            }

            current.Append(sentence).Append('\n');
            currentBytes += lineBytes;
        }

        if (current.Length > 0) chunks.Add(current.ToString());
        return chunks.Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
    }

    private static IEnumerable<string> SplitByUtf8Bytes(string text, int maxBytes)
    {
        var sb = new StringBuilder();
        var bytes = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var step = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            var charBytes = Encoding.UTF8.GetByteCount(text.AsSpan(i, step));
            if (bytes + charBytes > maxBytes && sb.Length > 0)
            {
                yield return sb.ToString();
                sb.Clear();
                bytes = 0;
            }
            sb.Append(text, i, step);
            bytes += charBytes;
            if (step == 2) i++;
        }
        if (sb.Length > 0) yield return sb.ToString();
    }
}
