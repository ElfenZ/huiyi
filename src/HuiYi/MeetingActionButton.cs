using System.Windows.Controls;
using System.Windows.Input;

namespace HuiYi.App;

/// A dual-purpose start/end button: a release must never execute a different action from its press.
public sealed class MeetingActionButton : Button
{
    internal object? ListeningRun { get; set; }
    private object? mouseListeningRun;
    private object? spaceListeningRun;
    private bool suppressClick;

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        mouseListeningRun = ListeningRun;
        base.OnMouseLeftButtonDown(e);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        suppressClick = mouseListeningRun != ListeningRun;
        try { base.OnMouseLeftButtonUp(e); }
        finally { suppressClick = false; }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key is Key.Space or Key.Enter)
        {
            // A held Enter would otherwise run the new action as soon as the label changes.
            if (e.IsRepeat) { e.Handled = true; return; }
            if (e.Key == Key.Space) spaceListeningRun = ListeningRun;
        }
        base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        suppressClick = e.Key == Key.Space && spaceListeningRun != ListeningRun;
        try { base.OnKeyUp(e); }
        finally { suppressClick = false; }
    }

    protected override void OnClick()
    {
        if (!suppressClick) base.OnClick();
    }
}
