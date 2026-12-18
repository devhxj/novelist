using AwA.Arc;
using AwAUI.Shadcn;
using AwAUI.UI;

namespace Novelist.App.UI.Theme;

public static class NovelistTheme
{
    public static void Apply(UIRoot? root, bool isDark)
    {
        if (root is null)
        {
            return;
        }

        ShadcnTheme.SetDark(root, isDark);
        ArcTheme.SetDark(root, isDark);

        // 同步切换根元素的 data-theme，确保 Styles/app.css 的双套语义色变量立即生效。
        root.RootElement?.SetAttributeOverride("data-theme", isDark ? "dark" : "light");
    }
}
