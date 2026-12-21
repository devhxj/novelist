using AwAUI.UI;
using Novelist.App.UI.State;

namespace Novelist.App.UI.Components.Sidebar;

public sealed class Harbor : Component
{
    private static readonly Lazy<ImageSource> Day = new(() => Load("jade"));
    private static readonly Lazy<ImageSource> Night = new(() => Load("night"));

    private static ImageSource Load(string theme)
    {
        var path = $"Novelist.App.Assets.harbor-{theme}.png";
        using var stream = typeof(Harbor).Assembly.GetManifestResourceStream(path)
            ?? throw new InvalidOperationException(path);
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return ImageSource.FromBytes(bytes.ToArray(), path);
    }

    protected override Node Build() => new Image
    {
        Source = (Use<AppState>().IsDark ? Night : Day).Value,
        Class = "w-full h-full pointer-events-none",
        Style = "object-fit: cover;"
    };
}
