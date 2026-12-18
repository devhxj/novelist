using Novelist.Contracts.App;

namespace Novelist.Tests;

public sealed class Wave0DomainConstantsTests
{
    [Theory]
    [InlineData("deepseek/deepseek-chat", "DeepSeek", "deepseek", "deepseek-chat")]
    [InlineData("zhipu/glm-4.5", "智谱 GLM", "zhipu", "glm-4.5")]
    [InlineData("openrouter/anthropic/claude-3.5-sonnet", "OpenRouter", "openrouter", "anthropic/claude-3.5-sonnet")]
    public void LlmModelKeySplitParsesProviderKeyAndModelIdOnFirstSlash(
        string key,
        string displayName,
        string expectedProviderKey,
        string expectedModelId)
    {
        var model = new AvailableModelPayload(key, displayName, expectedModelId, 128_000, 8_192, true, ["medium"], false);

        var (providerKey, modelId) = LlmModelKey.Split(model);

        Assert.Equal(expectedProviderKey, providerKey);
        Assert.Equal(expectedModelId, modelId);
    }

    [Theory]
    [InlineData("book.txt", ReferenceSourceKinds.Text)]
    [InlineData("BOOK.TXT", ReferenceSourceKinds.Text)]
    [InlineData("book.md", ReferenceSourceKinds.Markdown)]
    [InlineData("book.markdown", ReferenceSourceKinds.Markdown)]
    public void ReferenceSourceKindsMapsTxtToBackendTextContract(string path, string expected)
    {
        Assert.Equal(expected, ReferenceSourceKinds.FromFilePath(path));
    }

    [Fact]
    public void StoryArcAndReaderPerspectiveConstantsMatchBackendEnums()
    {
        Assert.Equal(["main", "sub", "character", "background"], StoryArcTypes.All);
        Assert.DoesNotContain("subplot", StoryArcTypes.All);

        Assert.Equal(["known", "suspense", "misconception"], ReaderPerspectiveTypes.All);
        Assert.DoesNotContain("mystery", ReaderPerspectiveTypes.All);
        Assert.DoesNotContain("misunderstanding", ReaderPerspectiveTypes.All);
    }

    [Fact]
    public void SkillPathConventionsBuildValidUserBuiltinAndNovelPaths()
    {
        Assert.Equal("/builtin/skills/pacing.md", SkillPathConventions.BuildPath("builtin", "pacing"));
        Assert.Equal("~/.novelist/skills/my-style.md", SkillPathConventions.BuildPath("user", "my-style"));
        Assert.Equal("skills/local-rule.md", SkillPathConventions.BuildPath("novel", "local-rule"));

        Assert.True(SkillPathConventions.IsSkillPath("~/.novelist/skills/my-style.md"));
        Assert.False(SkillPathConventions.IsSkillPath("/user/skills/my-style.md"));
        Assert.True(SkillPathConventions.IsReadOnly("/builtin/skills/pacing.md"));
        Assert.False(SkillPathConventions.IsReadOnly("~/.novelist/skills/my-style.md"));
    }
}
