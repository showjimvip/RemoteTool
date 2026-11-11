using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace RemoteTool.Common
{
    // Captures individual monitors and encodes each as a JPEG frame.
    // Monitor 0 is the primary screen; additional monitors are indexed
    // in the order returned by Screen.AllScreens.
    internal class ScreenCapturer
    {
        private static readonly ImageCodecInfo _jpegEncoder =
            ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

        public int Width { get { return Screen.PrimaryScreen.Bounds.Width; } }
        public int Height { get { return Screen.PrimaryScreen.Bounds.Height; } }

        public int MonitorCount
        {
            get
            {
                try { return Screen.AllScreens.Length; }
                catch { return 1; }
            }
        }

        public Rectangle GetMonitorBounds(int index)
        {
            try
            {
                Screen[] screens = Screen.AllScreens;
                if (index >= 0 && index < screens.Length)
                    return screens[index].Bounds;
            }
            catch { }
            return Screen.PrimaryScreen.Bounds;
        }

        // Capture a specific monitor and return JPEG bytes.
        // Uses a fresh thread so SetThreadDesktop can switch to the Winlogon
        // desktop when the screen is locked. Once a thread calls GDI functions
        // (GetDC/BitBlt via CopyFromScreen), it becomes bound to that desktop
        // and SetThreadDesktop fails. A fresh thread avoids this.
        public byte[] CaptureJpeg(int monitorIndex, int quality)
        {
            byte[] result = null;
            var done = new ManualResetEventSlim(false);
            var t = new Thread(() =>
            {
                try
                {
                    DesktopHelper.SwitchToInputDesktop();
                    result = CaptureInternal(monitorIndex, quality);
                }
                catch { }
                finally { done.Set(); }
            });
            t.IsBackground = true;
            t.Start();
            done.Wait(2000);
            return result;
        }

        private byte[] CaptureInternal(int monitorIndex, int quality)
        {
            Rectangle bounds = GetMonitorBounds(monitorIndex);
            if (bounds.Width <= 0 || bounds.Height <= 0) return null;
            using (var bmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb))
            using (var g = Graphics.FromImage(bmp))
            {
                g.CopyFromScreen(bounds.X, bounds.Y, 0, 0, bmp.Size, CopyPixelOperation.SourceCopy);
                var ep = new EncoderParameters(1);
                ep.Param[0] = new EncoderParameter(Encoder.Quality, (long)Math.Max(5, Math.Min(100, quality)));
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, _jpegEncoder, ep);
                    return ms.ToArray();
                }
            }
        }
    }
}
