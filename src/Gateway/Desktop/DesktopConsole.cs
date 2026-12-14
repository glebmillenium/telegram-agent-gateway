using System.Runtime.InteropServices;

namespace GatewayTray;

internal static class DesktopConsole
{
    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int standardHandle);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint processId);

    internal static void AttachIfNeeded()
    {
        // Keep pipes supplied by CLI callers. Interactive CLI may inherit a parent console.
        nint output = GetStdHandle(-11), error = GetStdHandle(-12);
        if ((output == 0 || output == -1) && (error == 0 || error == -1))
            AttachConsole(uint.MaxValue);
    }
}
