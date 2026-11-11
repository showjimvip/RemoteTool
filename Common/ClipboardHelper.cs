using System;
using System.Runtime.InteropServices;
using System.Text;

namespace RemoteTool.Common
{
    // Reads/writes clipboard text from any thread using Win32 API.
    // Avoids the STA-thread requirement of System.Windows.Forms.Clipboard.
    internal static class ClipboardHelper
    {
        private const uint CF_UNICODETEXT = 13;
        private const uint GMEM_MOVEABLE = 0x0002;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr GetClipboardData(uint uFormat);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr EmptyClipboard();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalUnlock(IntPtr hMem);

        // Returns current clipboard text, or null if unavailable.
        public static string GetText()
        {
            try
            {
                if (!OpenClipboard(IntPtr.Zero)) return null;
                try
                {
                    IntPtr hData = GetClipboardData(CF_UNICODETEXT);
                    if (hData == IntPtr.Zero) return null;
                    IntPtr pText = GlobalLock(hData);
                    if (pText == IntPtr.Zero) return null;
                    try
                    {
                        return Marshal.PtrToStringUni(pText);
                    }
                    finally { GlobalUnlock(hData); }
                }
                finally { CloseClipboard(); }
            }
            catch { return null; }
        }

        // Sets clipboard text. Silently fails if the clipboard is locked.
        public static void SetText(string text)
        {
            if (text == null) text = "";
            try
            {
                byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
                if (!OpenClipboard(IntPtr.Zero)) return;
                try
                {
                    EmptyClipboard();
                    IntPtr hMem = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes.Length);
                    if (hMem == IntPtr.Zero) return;
                    IntPtr pMem = GlobalLock(hMem);
                    if (pMem != IntPtr.Zero)
                    {
                        Marshal.Copy(bytes, 0, pMem, bytes.Length);
                        GlobalUnlock(hMem);
                        SetClipboardData(CF_UNICODETEXT, hMem);
                    }
                }
                finally { CloseClipboard(); }
            }
            catch { }
        }
    }
}
