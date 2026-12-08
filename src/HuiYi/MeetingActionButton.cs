using System.Windows.Controls;
using System.Windows.Input;

namespace HuiYi.App;

/// A dual-purpose start/end button: a release must never execute a different action from its press.
public sealed class MeetingActionButton : Button
{
    internal string? SessionId { get; set; }
    private string? mouseSessionId;
    private string? spaceSessionId;
    private bool suppressClick;

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        mouseSessionId = SessionId;
        base.OnMouseLeftButtonDown(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        suppressClick = mouseSessionId != SessionId;
        try { base.OnMouseLeftButtonUp(e); }
        finally { suppressClick = false; }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key is Key.Space or Key.Enter)
        {
            // A held Enter would otherwise run the new action as soon as the label changes.
            if (e.IsRepeat) { e.Handled = true; return; }
            if (e.Key == Key.Space) spaceSessionId = SessionId;
        }
        base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        suppressClick = e.Key == Key.Space && spaceSessionId != SessionId;
        try { base.OnKeyUp(e); }
        finally { suppressClick = false; }
    }

    protected override void OnClick()
    {
        if (!suppressClick) base.OnClick();
    }
}
