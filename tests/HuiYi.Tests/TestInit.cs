using System.Runtime.CompilerServices;

namespace HuiYi.Tests;

internal static class TestInit
{
    [ModuleInitializer]
    internal static void Init()
    {
        var root = Directory.CreateTempSubdirectory("huiyi-tests-").FullName;
        Paths.Roaming = Path.Combine(root, "roaming");
        Paths.Local = Path.Combine(root, "local");
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Directory.Delete(root, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        };
        WindowsPlatform.EnsureRegistered();
    }
}
