using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Aiflow.Service.Desktop;

/// <summary>
/// Native Windows error dialog for headless GUI launches when startup cannot continue (e.g. deferred home migration).
/// </summary>
public static class UserAlert
{
    private const uint MbOk = 0x00000000;
    private const uint MbIconError = 0x00000010;
    private const uint MbSetForeground = 0x00010000;
    private const uint MbTopMost = 0x00040000;

    /// <summary>Displays a native error dialog on Windows; no-op on other platforms.</summary>
    public static void ShowError(string title, string message)
    {
        if (OperatingSystem.IsWindows())
        {
            _ = Native.MessageBoxW(0, message, title, MbOk | MbIconError | MbSetForeground | MbTopMost);
        }
    }

    /// <summary>True when stderr is attached to an interactive console window (not redirected and not headless).</summary>
    public static bool HasInteractiveConsole() =>
        !Console.IsErrorRedirected && (!OperatingSystem.IsWindows() || Native.GetConsoleWindow() != 0);

    [SupportedOSPlatform("windows")]
    private static class Native
    {
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern int MessageBoxW(nint hwnd, string text, string caption, uint type);

        [DllImport("kernel32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static extern nint GetConsoleWindow();
    }
}
