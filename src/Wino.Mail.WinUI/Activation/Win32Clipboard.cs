using System;
using System.Runtime.InteropServices;

namespace Wino.Mail.WinUI.Activation;

/// <summary>
/// Plain Win32 clipboard writes. A toast button can start Wino without a window or dispatcher, where the WinRT
/// clipboard is unreliable; the system keeps this data after the process exits.
/// </summary>
internal static partial class Win32Clipboard
{
    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;

    public static bool TrySetText(string text)
    {
        // Another process can hold the clipboard briefly.
        for (var attempt = 0; attempt < 10; attempt++)
        {
            if (OpenClipboard(IntPtr.Zero))
            {
                try
                {
                    return EmptyClipboard() && SetUnicodeText(text);
                }
                finally
                {
                    CloseClipboard();
                }
            }

            System.Threading.Thread.Sleep(50);
        }

        return false;
    }

    private static bool SetUnicodeText(string text)
    {
        var bytes = (text.Length + 1) * 2;
        var memory = GlobalAlloc(GMEM_MOVEABLE, (nuint)bytes);
        if (memory == IntPtr.Zero)
            return false;

        var target = GlobalLock(memory);
        if (target == IntPtr.Zero)
        {
            GlobalFree(memory);
            return false;
        }

        try
        {
            Marshal.Copy(text.ToCharArray(), 0, target, text.Length);
            Marshal.WriteInt16(target, text.Length * 2, 0);
        }
        finally
        {
            GlobalUnlock(memory);
        }

        // On success the system owns the memory.
        if (SetClipboardData(CF_UNICODETEXT, memory) != IntPtr.Zero)
            return true;

        GlobalFree(memory);
        return false;
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(IntPtr hWndNewOwner);

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyClipboard();

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr GlobalAlloc(uint uFlags, nuint dwBytes);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr GlobalLock(IntPtr hMem);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(IntPtr hMem);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial IntPtr GlobalFree(IntPtr hMem);
}
