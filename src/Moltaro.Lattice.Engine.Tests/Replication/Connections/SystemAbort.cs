using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Moltaro.Lattice.Engine.Tests.Replication.Connections;

// The abort of what waits on a socket without a word to .NET or to any token, as a driver or another part of the process
// can ask Windows for it. AtTheAbort.OnceAsync aborts one operation, and once.
internal static class SystemAbort
{
    // Why a test of such an abort skips elsewhere.
    public const string OnlyWindows = "Only Windows ends an operation of a socket by an abort.";

    // Aborts whatever the call meets on the socket until it returns, sends too. True says only that it found something, which
    // may have completed already; false that it found nothing, or that the socket is closed.
    public static bool Of(Socket socket)
    {
        try
        {
            return CancelIoEx(socket.SafeHandle, IntPtr.Zero);
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CancelIoEx(SafeHandle file, IntPtr overlapped);
}
