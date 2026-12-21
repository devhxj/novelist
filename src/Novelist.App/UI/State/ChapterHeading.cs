namespace Novelist.App.UI.State;

/// <summary>章节号和标题分开排版，始终保留磁盘上的原始标题。</summary>
internal static class ChapterHeading
{
    public static string Title(string title, int number)
    {
        var text = title.Trim();
        var prefix = $"第{number}章";
        if (text.StartsWith(prefix, StringComparison.Ordinal))
            text = text[prefix.Length..].TrimStart();

        // 导入标题本身可能已含中文章号，目录不重复显示。
        var end = text.IndexOf('章');
        if (text.StartsWith('第') && end > 1 && end <= 12 &&
            text.AsSpan(1, end - 1).IndexOfAnyExcept("〇零一二三四五六七八九十百千万两0123456789０１２３４５６７８９") < 0)
            text = text[(end + 1)..].TrimStart();
        return text.Length == 0 ? prefix : text;
    }
}
