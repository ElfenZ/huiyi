namespace HuiYi.CommandLine;

/// A command that ends with an exit code and a one-line reason on stderr.
internal sealed class ExitException(int code, string message) : Exception(message)
{
    /// The process exit code (see CliExitCodes).
    public int Code { get; } = code;
}

/// Exit codes of the tool, the same numbers as the channel's.
internal static class CliExitCodes
{
    /// The command ran and failed.
    public const int Failed = 1;
    /// The command line was wrong.
    public const int Usage = 2;
    /// The app could not be reached (or started).
    public const int Unreachable = 3;
    /// A meeting, group, template or to-do was not found.
    public const int NotFound = 4;
}
