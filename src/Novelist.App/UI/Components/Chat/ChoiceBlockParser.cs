using System.Text.Json;
using System.Text.RegularExpressions;

namespace Novelist.App.UI.Components.Chat;

public sealed record ChoiceParseResult(string CleanMarkdown, IReadOnlyList<string> Options);

/// <summary>
/// 解析 AI 访谈模式输出的 ```choices {"options": [...]} ``` 代码块（W1-01）。
/// 非合法 JSON 或无有效选项时安全回退原文本，绝不抛异常。
/// </summary>
public static partial class ChoiceBlockParser
{
    [GeneratedRegex(@"```choices\s*\r?\n([\s\S]*?)\r?\n?```", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ChoicesBlockRegex();

    public static ChoiceParseResult Parse(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return new ChoiceParseResult(string.Empty, Array.Empty<string>());
        }

        var match = ChoicesBlockRegex().Match(markdown);
        if (!match.Success)
        {
            return new ChoiceParseResult(markdown, Array.Empty<string>());
        }

        var jsonBody = match.Groups[1].Value.Trim();
        var options = TryExtractOptions(jsonBody);
        if (options.Count == 0)
        {
            return new ChoiceParseResult(markdown, Array.Empty<string>());
        }

        var cleaned = ChoicesBlockRegex().Replace(markdown, string.Empty, count: 1).Trim();
        return new ChoiceParseResult(cleaned, options);
    }

    private static IReadOnlyList<string> TryExtractOptions(string jsonBody)
    {
        if (string.IsNullOrWhiteSpace(jsonBody))
        {
            return Array.Empty<string>();
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonBody);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("options", out var optionsElem) ||
                optionsElem.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<string>();
            }

            var list = new List<string>();
            foreach (var item in optionsElem.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var text = item.GetString()?.Trim();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        list.Add(text);
                    }
                }
            }

            return list;
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }
}
