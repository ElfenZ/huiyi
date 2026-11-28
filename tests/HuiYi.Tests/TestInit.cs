using System.Runtime.CompilerServices;

namespace HuiYi.Tests;

internal static class TestInit
{
    [ModuleInitializer]
    internal static void Init() => WindowsPlatform.EnsureRegistered();
}
