using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RemoteTool.Common
{
    /// <summary>
    /// Loads the application icon from the executable with proper alpha transparency.
    /// Uses PrivateExtractIcons for best quality, falls back to ExtractAssociatedIcon.
    /// </summary>
    internal static class IconHelper
    {
        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint PrivateExtractIcons(string lpszFile, int nIconIndex,
            int cxIcon, int cyIcon, IntPtr[] phicon, uint[] piconid, uint nIcons, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyIcon(IntPtr hIcon);

        public static Icon LoadAppIcon()
        {
            string exePath = Application.ExecutablePath;

            // Try PrivateExtractIcons for a 32x32 icon with full alpha channel.
            try
            {
                IntPtr[] hicons = new IntPtr[1];
                uint[] ids = new uint[1];
                uint count = PrivateExtractIcons(exePath, 0, 32, 32, hicons, ids, 1, 0);
                if (count > 0 && hicons[0] != IntPtr.Zero)
                {
                    Icon original = Icon.FromHandle(hicons[0]);
                    Icon clone = (Icon)original.Clone();
                    original.Dispose();
                    DestroyIcon(hicons[0]);
                    return clone;
                }
            }
            catch { }

            // Fallback: ExtractAssociatedIcon (works well with BMP-based ICO).
            try { return Icon.ExtractAssociatedIcon(exePath); } catch { }
            return null;
        }
    }
}
