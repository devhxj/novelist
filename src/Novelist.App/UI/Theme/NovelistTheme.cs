using AwA.Arc;
using AwAUI.Shadcn;
using AwAUI.UI;

namespace Novelist.App.UI.Theme;

internal sealed record Palette(
    string Id, string Name, bool Dark, string Paper, string Sidebar, string Card,
    string Ink, string Muted, string Border, string Tint, string Accent, string OnAccent)
{
    // 预览、工作区和自绘图形共用同一份颜色，避免切换主题后各处显示不同。
    public KeyValuePair<string, string>[] Colors { get; } =
    [
        new("--background", Paper), new("--foreground", Ink),
        new("--card", Card), new("--card-foreground", Ink),
        new("--popover", Card), new("--popover-foreground", Ink),
        new("--primary", Accent), new("--primary-foreground", OnAccent),
        new("--secondary", Sidebar), new("--secondary-foreground", Ink),
        new("--muted", Sidebar), new("--muted-foreground", Muted),
        new("--accent", Tint), new("--accent-foreground", Ink),
        new("--border", Border), new("--input", Border), new("--ring", Accent),
        new("--sidebar", Sidebar), new("--sidebar-foreground", Ink),
        new("--sidebar-primary", Accent), new("--sidebar-primary-foreground", OnAccent),
        new("--sidebar-accent", Tint), new("--sidebar-accent-foreground", Ink),
        new("--sidebar-border", Border), new("--sidebar-ring", Accent),
        new("--bubble-user", Tint), new("--bubble-user-foreground", Ink),
        new("--action-save", Accent), new("--action-save-foreground", OnAccent)
    ];
}

public static class NovelistTheme
{
    internal static readonly IReadOnlyList<Palette> All = Array.AsReadOnly<Palette>(
    [
        new("jade", "青瓷", false, "#fdfcf8", "#edf3f1", "#ffffff",
            "#192e2a", "#526b65", "#d1dfda", "#d5e9e1", "#126751", "#ffffff"),
        new("paper", "暖纸", false, "#faf7ee", "#f1ecdf", "#fffdf7",
            "#332e24", "#706752", "#dfd6c1", "#e7e6cf", "#556b2f", "#ffffff"),
        new("mist", "云雾", false, "#f7f9fd", "#edf1f8", "#ffffff",
            "#1c2b44", "#536681", "#d4deed", "#dbe7fb", "#305eae", "#ffffff"),
        new("night", "夜航", true, "#151b26", "#101621", "#1d2533",
            "#e9eef8", "#a6b5cb", "#344155", "#293f60", "#91bcff", "#0d203b"),
        new("pine", "松墨", true, "#141f1d", "#101917", "#1c2a27",
            "#e6f1ed", "#a0b8b1", "#334842", "#224b40", "#77d5b4", "#0c2a20"),
        new("iris", "暮紫", true, "#1e1c29", "#181621", "#282536",
            "#f1edf9", "#b8aecb", "#423e55", "#41365e", "#c9afff", "#26193c")
    ]);

    internal static Palette Find(string? id, bool dark) =>
        All.FirstOrDefault(p => p.Dark == dark && p.Id == id) ?? All.First(p => p.Dark == dark);

    public static void Apply(UIRoot? root, bool isDark) => Apply(root, Find(null, isDark));

    internal static void Apply(UIRoot? root, Palette palette)
    {
        if (root is null) return;

        ShadcnTheme.SetDark(root, palette.Dark);
        ArcTheme.SetDark(root, palette.Dark);
        // 把 Arc 控件和工作区的语义色应用到同一个窗口根节点。
        var arc = new ArcThemeBuilder(ArcThemeState.Default)
            .Dark(palette.Dark).Accent(palette.Accent).CornerScale(0.5)
            .CssVariable("--arc-background", palette.Paper)
            .CssVariable("--arc-surface", palette.Card)
            .CssVariable("--arc-surface-raised", palette.Card)
            .CssVariable("--arc-surface-muted", palette.Sidebar)
            .CssVariable("--arc-foreground", palette.Ink)
            .CssVariable("--arc-text-secondary", palette.Muted)
            .CssVariable("--arc-text-muted", palette.Muted)
            .CssVariable("--arc-border", palette.Border)
            .CssVariable("--arc-accent", palette.Accent)
            .CssVariable("--arc-accent-foreground", palette.OnAccent)
            .Build();
        ArcThemeManager.ApplyToRoot(root, arc);
        root.RootElement?.SetAttributeOverride("data-theme", palette.Dark ? "dark" : "light");
        root.RootElement?.SetStyleOverrides(palette.Colors);
    }
}
