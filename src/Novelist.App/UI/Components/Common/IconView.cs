using AwA.Arc;
using AwAUI.Svg;
using AwAUI.UI;

namespace Novelist.App.UI.Components.Common;

/// <summary>
/// 基于 <see cref="ArcIcons"/> 的统一矢量图标组件，替代原 lucide-react。
/// </summary>
public sealed class IconView : Component
{
    public SvgDocument? Document { get; set; }
    public int Size { get; set; } = 16;
    public string? Class { get; set; }

    protected override void AdoptProps(Component other)
    {
        base.AdoptProps(other);
        if (other is IconView next)
        {
            Document = next.Document;
            Class = next.Class;
            Size = next.Size;
        }
    }

    protected override Node Build()
    {
        var doc = Document ?? ArcIcons.Circle;
        var cls = string.IsNullOrWhiteSpace(Class) ? "shrink-0" : $"shrink-0 {Class}";
        return new Icon(doc)
        {
            Key = doc,
            Size = $"{Size}px",
            Class = cls
        };
    }
}

/// <summary>
/// Novelist 矢量 Logo（羽笔书页标志）。
/// </summary>
public sealed class LogoView : Component
{
    private static readonly SvgDocument LogoSvg = SvgDocument.Parse(
        """
        <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64" fill="none">
          <rect x="4" y="4" width="56" height="56" rx="14" fill="#556b2f"/>
          <path d="M20 44V20l12 16 12-16v24" stroke="#faf7ec" stroke-width="5" stroke-linecap="round" stroke-linejoin="round"/>
          <circle cx="48" cy="18" r="4" fill="#d9c67a"/>
        </svg>
        """);

    public int Size { get; set; } = 28;
    public string? Class { get; set; }

    protected override Node Build()
    {
        return new Svg(LogoSvg)
        {
            Width = Size,
            Height = Size,
            Class = Class ?? string.Empty
        };
    }
}
