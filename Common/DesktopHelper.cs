using System;
using System.Runtime.InteropServices;

namespace RemoteTool.Common
{
    // Switches the current thread to the desktop that currently receives input.
    // When the screen is locked, the input desktop is the Winlogon (secure)
    // desktop. By calling SetThreadDesktop before capture/input, we can
    // capture the lock screen and send keyboard/mouse input to it.
    //
    // Requires the process to run elevated (admin) for Winlogon access.
    internal static class DesktopHelper
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetThreadDesktop(IntPtr hDesktop);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseDesktop(IntPtr hDesktop);

        [DllImport("gdi32.dll")]
        private static extern void GdiFlush();

        private const uint MAXIMUM_ALLOWED = 0x02000000;
        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint DESKTOP_READOBJECTS = 0x0001;
        private const uint DESKTOP_WRITEOBJECTS = 0x0080;

        public static bool SwitchToInputDesktop()
        {
            try
            {
                GdiFlush();
                // Try MAXIMUM_ALLOWED first (gets whatever rights the process has).
                IntPtr hDesk = OpenInputDesktop(0, false, MAXIMUM_ALLOWED);
                if (hDesk == IntPtr.Zero)
                {
                    // Fall back to specific access rights.
                    hDesk = OpenInputDesktop(0, false, GENERIC_READ | GENERIC_WRITE | DESKTOP_READOBJECTS | DESKTOP_WRITEOBJECTS);
                    if (hDesk == IntPtr.Zero)
                    {
                        // Last resort: read-only (screen capture only, no input).
                        hDesk = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
                        if (hDesk == IntPtr.Zero) return false;
                    }
                }
                bool ok = SetThreadDesktop(hDesk);
                CloseDesktop(hDesk);
                return ok;
            }
            catch { return false; }
        }
    }
}
