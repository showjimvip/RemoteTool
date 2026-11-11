using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace RemoteTool.ClientApp
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        private static void Main(string[] args)
        {
            // Single-instance: prevent multiple Client.exe from running.
            bool createdNew;
            using (var mutex = new Mutex(true, "RemoteTool.Client.SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    // Another instance is already running, exit silently.
                    return;
                }

                try { SetProcessDPIAware(); } catch { }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);

                string relayAddr = null;
                for (int i = 0; i < args.Length; i++)
                {
                    if ((args[i] == "--relay-addr" || args[i] == "/relay-addr") && i + 1 < args.Length)
                        relayAddr = args[++i];
                }

                Application.Run(new ClientUI.UnifiedForm(relayAddr));
            }
        }
    }
}
