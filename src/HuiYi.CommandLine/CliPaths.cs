namespace HuiYi.CommandLine;

/// Where the data folder is: `--data`, else HUIYI_DATA, else the folder the app itself uses. Nothing is created.
internal static class CliPaths
{
    /// The roaming folder the commands read and whose channel they talk to.
    public static string Roaming(string? dataOption)
    {
        var given = !string.IsNullOrWhiteSpace(dataOption) ? dataOption : Environment.GetEnvironmentVariable("HUIYI_DATA");
        if (!string.IsNullOrWhiteSpace(given)) return Path.GetFullPath(given);
        // The Mac app keeps its files in Application Support/HuiYi (MacPlatform.Roaming); Windows uses %APPDATA%\HuiYi.
        if (OperatingSystem.IsMacOS())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Library", "Application Support", "HuiYi");
        return Paths.Roaming;
    }
}
