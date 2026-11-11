using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace RemoteTool.RelayServer
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        private static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        private const int SW_RESTORE = 9;

        [STAThread]
        private static void Main(string[] args)
        {
            // Single-instance check: prevent multiple relay servers.
            bool createdNew;
            using (var mutex = new Mutex(true, "Global\\RemoteTool_RelayServer_SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    // Another instance is running — try to bring it to front.
                    var processes = System.Diagnostics.Process.GetProcessesByName(
                        System.IO.Path.GetFileNameWithoutExtension(System.Reflection.Assembly.GetEntryAssembly().Location));
                    foreach (var p in processes)
                    {
                        if (p.Id != System.Diagnostics.Process.GetCurrentProcess().Id)
                        {
                            ShowWindowAsync(p.MainWindowHandle, SW_RESTORE);
                            SetForegroundWindow(p.MainWindowHandle);
                            break;
                        }
                    }
                    return;
                }

                try { SetProcessDPIAware(); } catch { }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                int port = 9900;
                for (int i = 0; i < args.Length; i++)
                {
                    if ((args[i] == "--port" || args[i] == "/port") && i + 1 < args.Length)
                    {
                        int p; if (int.TryParse(args[++i], out p)) port = p;
                    }
                }

                Application.Run(new RelayUI.RelayForm(port));
            }
        }
    }
}
