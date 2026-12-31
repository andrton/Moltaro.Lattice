using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Moltaro.Lattice.Engine.Tests.Replication.Connections;

// The abort of what waits on a socket without a word to .NET or to any token, as a driver or another part of the process
// can ask Windows for it.
internal static class SystemAbort
{
    // Why a test of such an abort skips elsewhere.
    public const string OnlyWindows = "Only Windows ends an operation of a socket by an abort.";

    // Aborts what waits on the socket, once something does.
    public static Task OnceAsync(Socket socket) => Eventually.HoldsAsync(() => Of(socket), "Nothing waited on the socket.");

    // False when nothing waited on the socket, or it is closed.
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
