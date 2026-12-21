using AwAUI.UI;
using Novelist.App.UI.State;

namespace Novelist.App.UI.Components.Content;

/// <summary>正文按整章原文保存，排版时只折叠与章节名一致的 Markdown 标题。</summary>
public sealed class Manuscript : Component
{
    public Action<string>? OnEdit { get; set; }

    private readonly Ref<Element> _input = new();
    private readonly ScrollController _scroll = new();
    private string _prefix = "";
    private string? _lastText;
    private string? _title;
    private bool _crlf;
    private int _lastCaret = -1;
    private string? _paintedText;

    protected override void OnMount()
    {
        base.OnMount();
        if (Root?.Host is { } host) host.FrameCompleted += FollowCaret;
    }

    protected override void OnUnmount()
    {
        if (Root?.Host is { } host) host.FrameCompleted -= FollowCaret;
        base.OnUnmount();
    }

    // 滚轮由外层容器处理。只在输入或移动光标时跟随它，避免把正在回读的作者拉回原处。
    private void FollowCaret(UIHost host)
    {
        if (_input.Current is not InputElement { IsFocused: true } input ||
            host.Root.Input.TextInputMethod?.Client is not { } client ||
            _scroll.Element is not { } viewport) return;
        var caret = input.SelectionFocus;
        if (_lastCaret == caret && ReferenceEquals(_paintedText, input.Value)) return;
        _lastCaret = caret;
        _paintedText = input.Value;
        if (_scroll.MaxOffset.Y <= 0) return;
        var rect = client.GetCaretRect();
        var bounds = viewport.BoundingRect;
        var top = rect.Top / host.ContentScale - bounds.Top;
        var bottom = rect.Bottom / host.ContentScale - bounds.Bottom;
        if (top < 0 || bottom > 0)
            _scroll.JumpTo(0, _scroll.OffsetY + (top < 0 ? top : bottom));
    }

    protected override Node Build()
    {
        var app = Use<AppState>();
        if (app.ActiveTab is not { } tab || app.ActiveChapterNumber is not { } number)
            return new Div();
        var size = app.TextSizeCell.Value;
        // 输入期间保持同一段映射，不能把作者刚键入的第一行突然吞掉。
        if (_title != tab.Title || !string.Equals(_lastText, tab.Content, StringComparison.Ordinal))
        {
            _prefix = HeadingPrefix(tab.Content, tab.Title, number);
            _lastText = tab.Content;
            _title = tab.Title;
            _crlf = tab.Content.Contains("\r\n", StringComparison.Ordinal);
        }

        if (app.PendingHighlightCell.Value is { } hit && hit.Path == tab.Path)
            Root?.RequestAfterLayout(ApplySearch);

        var editor = new TextArea
        {
            Id = "manuscript",
            Ref = _input,
            Value = tab.Content[_prefix.Length..],
            ReadOnly = tab.ReadOnly,
            Placeholder = "从这里开始写作…",
            Class = "manuscript w-full shrink-0",
            Style = $"min-height: 100%; font-size: {size}px; line-height: {size * 2}px;",
            OnInput = e =>
            {
                var value = _crlf ? e.Value.ReplaceLineEndings("\r\n") : e.Value;
                _lastText = _prefix + value;
                OnEdit?.Invoke(_lastText);
            }
        };
        return new Div
        {
            Id = "page-scroll",
            Class = "flex-1 min-h-0 flex flex-col novelist-scroll",
            ScrollController = _scroll,
            Children = { editor }
        };
    }

    private void ApplySearch()
    {
        if (!IsMounted) return;
        var app = Use<AppState>();
        var hit = app.PendingHighlightCell.Peek();
        if (hit is null || _input.Current is not InputElement input ||
            app.ActiveTab is not { } tab || tab.Path != hit.Path) return;

        // 检索位置按 Unicode 码点，输入框使用规范化换行后的 UTF-16 偏移。
        int Offset(int pos)
        {
            var index = 0;
            foreach (var rune in tab.Content.EnumerateRunes())
            {
                if (pos-- <= 0) break;
                index += rune.Utf16SequenceLength;
            }
            return index <= _prefix.Length ? 0 : tab.Content[_prefix.Length..index].ReplaceLineEndings("\n").Length;
        }

        _lastCaret = -1;
        input.Focus();
        input.SetSelectionRange(Offset(hit.MatchPos), Offset(hit.MatchPos + hit.MatchLen));
        app.PendingHighlightCell.Value = null;
    }

    internal static string HeadingPrefix(string content, string title, int number)
    {
        if (!content.StartsWith("# ", StringComparison.Ordinal)) return "";
        var end = content.IndexOf('\n');
        if (end < 0 || ChapterHeading.Title(content[2..end], number) != ChapterHeading.Title(title, number))
            return "";
        end++;
        if (content.AsSpan(end).StartsWith("\r\n")) end += 2;
        else if (end < content.Length && content[end] == '\n') end++;
        return content[..end];
    }
}
