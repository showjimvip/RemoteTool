using System;
using System.Runtime.InteropServices;
using System.Threading;
using RemoteTool.Relay;

namespace RemoteTool.RelayServer
{
    // 控制台版中转服务器：与图形界面版共用同一个 RelayCore（注册/配对/转发逻辑不变）。
    // 不依赖 WinForms 桌面运行时，NativeAOT 编译后体积约 10MB，且无需安装 .NET。
    internal static class ConsoleProgram
    {
        private static readonly object _writeLock = new object();

        private static int Main()
        {
            Console.Title = "RemoteTool - 中转服务器";
            DisableQuickEdit();   // 防止鼠标点击控制台进入标记模式后挂起服务

            bool createdNew;
            using (var mutex = new Mutex(true, @"Global\RemoteTool.RelayServer.SingleInstance", out createdNew))
            {
                if (!createdNew)
                {
                    Console.WriteLine("服务端已在运行中。");
                    return 0;
                }

                var relay = new RelayCore(9900);
                relay.Log += s => Write("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + s, ConsoleColor.Gray);

                // RelayCore.Start() 是 async void，启动后立即返回；
                // 控制台没有消息循环，主线程必须在这里驻留，否则进程会直接退出。
                var exitEvent = new ManualResetEventSlim(false);
                Console.CancelKeyPress += delegate(object s, ConsoleCancelEventArgs e)
                {
                    e.Cancel = true;
                    try { relay.Stop(); } catch { }
                    exitEvent.Set();
                };

                Write("正在启动... (按 Ctrl+C 或关闭窗口停止服务)", ConsoleColor.Cyan);
                try { relay.Start(); }
                catch (Exception ex)
                {
                    Write("启动失败: " + ex.Message, ConsoleColor.Red);
                    return 1;
                }
                exitEvent.Wait();
            }
            return 0;
        }

        private static void Write(string text, ConsoleColor color)
        {
            lock (_writeLock)
            {
                Console.ForegroundColor = color;
                Console.WriteLine(text);
                Console.ResetColor();
            }
        }

        // 禁用控制台快速编辑模式，避免误点窗口进入标记状态导致网络线程输出阻塞。
        private static void DisableQuickEdit()
        {
            try
            {
                IntPtr h = GetStdHandle(-10); // STD_INPUT_HANDLE
                uint mode;
                if (!GetConsoleMode(h, out mode)) return;
                mode &= ~0x40u; // ENABLE_QUICK_EDIT_MODE
                mode |= 0x80u;  // ENABLE_EXTENDED_FLAGS
                SetConsoleMode(h, mode);
            }
            catch { }
        }

        [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int nStdHandle);
        [DllImport("kernel32.dll")] private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);
        [DllImport("kernel32.dll")] private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);
    }
}
