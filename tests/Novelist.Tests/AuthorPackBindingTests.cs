using Novelist.Contracts.App;

namespace Novelist.Tests;

public sealed class AuthorPackBindingTests
{
    [Theory]
    [InlineData(null, 50, true)]
    [InlineData(2L, 50, true)]
    [InlineData(3L, 50, false)]
    [InlineData(2L, 0, false)]
    public void FilterBySourceAndStrength(long? sourceId, int voice, bool expected)
    {
        var binding = new AuthorPackBinding("pack", new(Voice: voice), sourceId);
        var technique = new AuthorTechnique("voice", "转场", "用声音连接场景", [new(1, 3, 15), new(2, 1, 60)]);

        Assert.Equal(expected, binding.Allows(technique));
    }

    [Fact]
    public void ExplicitOffBlocksInheritance()
    {
        var book = new AuthorPackBinding("pack", new());
        var disabled = new AuthorPackBinding("", new());

        Assert.Same(book, new AuthorPackSelection(book, null).Effective);
        Assert.Same(disabled, new AuthorPackSelection(book, disabled).Effective);
    }
}
