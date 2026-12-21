namespace Novelist.Contracts.App;

/// <summary>模型键由供应商键和模型 ID 组成，显示名称不参与匹配。</summary>
public static class LlmModelKey
{
    public const char Separator = '/';

    public static string Format(string providerKey, string modelId)
        => $"{providerKey}{Separator}{modelId}";

    public static bool IsValid(string modelKey)
    {
        var (provider, model) = Split(modelKey);
        return !string.IsNullOrWhiteSpace(provider) && !string.IsNullOrWhiteSpace(model);
    }

    /// <summary>只按首个斜杠拆分，保留模型 ID 内的路径。</summary>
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
