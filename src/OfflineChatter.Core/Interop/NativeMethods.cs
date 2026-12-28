using System;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace OfflineChatter.Core.Interop;

internal static class NativeMethods
{
    private const uint HandleFlagInherit = 1;

    // Windows 2000+. .NET Framework sockets can otherwise survive in a child
    // process launched with redirected standard streams (e.g. an inference engine).
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    internal static void PreventInheritance(Socket socket)
    {
        if (!SetHandleInformation(socket.Handle, HandleFlagInherit, 0))
            throw new SocketException(Marshal.GetLastWin32Error());
    }
}
