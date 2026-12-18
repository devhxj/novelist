namespace Novelist.Contracts.App;

/// <summary>
/// 全仓单一真值契约常量与纯解析辅助（对齐 docs/architecture/04-data-contracts-and-engineering-standards.md）。
/// 严禁在 UI 层散落手写枚举或路径字面量。
/// </summary>
public static class LlmModelKey
{
    public const char Separator = '/';

    public static string Format(string providerKey, string modelId)
        => $"{providerKey}{Separator}{modelId}";

    /// <summary>
    /// 按首个 '/' 拆分模型键 "{providerKey}/{modelId}"（兼容含子斜杠的模型 ID，如 openrouter/anthropic/claude）。
    /// </summary>
    public static (string ProviderKey, string ModelId) Split(AvailableModelPayload model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return Split(model.Key, model.ProviderName);
    }

    public static (string ProviderKey, string ModelId) Split(string modelKey, string fallbackProviderKey = "")
    {
        if (!string.IsNullOrWhiteSpace(modelKey))
        {
            var slash = modelKey.IndexOf(Separator);
            if (slash > 0 && slash < modelKey.Length - 1)
            {
                return (modelKey[..slash], modelKey[(slash + 1)..]);
            }
        }

        return (fallbackProviderKey ?? string.Empty, modelKey ?? string.Empty);
    }
}

public static class ReferenceSourceKinds
{
    public const string Text = "text";
    public const string Markdown = "markdown";

    public static readonly IReadOnlyList<string> All = [Text, Markdown];

    public static string FromFilePath(string path)
        => Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase)
            ? Text
            : Markdown;
}

public static class StoryArcTypes
{
    public const string Main = "main";
    public const string Sub = "sub";
    public const string Character = "character";
    public const string Background = "background";

    public static readonly IReadOnlyList<string> All = [Main, Sub, Character, Background];
}

public static class ReaderPerspectiveTypes
{
    public const string Known = "known";
    public const string Suspense = "suspense";
    public const string Misconception = "misconception";

    public static readonly IReadOnlyList<string> All = [Known, Suspense, Misconception];
}

public static class TimelineCategories
{
    public const string Foreshadowing = "foreshadowing";
    public const string UserDirective = "user_directive";

    public static readonly IReadOnlyList<string> All = [Foreshadowing, UserDirective];
}

public static class SkillPathConventions
{
    public const string BuiltinPrefix = "/builtin/skills/";
    public const string UserPrefix = "~/.novelist/skills/";
    public const string NovelPrefix = "skills/";

    public static string BuildPath(string source, string name) => source switch
    {
        "builtin" => $"{BuiltinPrefix}{name}.md",
        "user" => $"{UserPrefix}{name}.md",
        _ => $"{NovelPrefix}{name}.md"
    };

    public static bool IsSkillPath(string? path)
        => !string.IsNullOrWhiteSpace(path) && (
            path.StartsWith(NovelPrefix, StringComparison.Ordinal) ||
            path.StartsWith(BuiltinPrefix, StringComparison.Ordinal) ||
            path.StartsWith(UserPrefix, StringComparison.Ordinal));

    public static bool IsReadOnly(string? path)
        => !string.IsNullOrWhiteSpace(path) &&
           path.StartsWith(BuiltinPrefix, StringComparison.Ordinal);
}
