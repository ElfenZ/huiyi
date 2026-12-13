namespace HuiYi.CommandLine;

/// Standard output that goes quiet when the reader hangs up (`huiyi follow | head`): a write that finds the pipe
/// closed sets `Closed` instead of failing, and the command ends with exit 0.
internal static class StdOut
{
    /// True once a write found the output closed.
    public static bool Closed { get; private set; }

    /// Writes `text` as it is.
    public static void Write(string text)
    {
        if (Closed) return;
        try { Console.Out.Write(text); }
        catch (IOException) { Closed = true; }
    }

    /// Writes `text` and a line end.
    public static void Line(string text) => Write(text + Environment.NewLine);
}
