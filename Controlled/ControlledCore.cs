using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using RemoteTool.Common;

namespace RemoteTool.Controlled
{
    // Controlled endpoint: connects to the relay with a machine identifier and
    // a verification code. The server assigns a fixed ID based on the machine
    // identifier. No local files are created.
    internal class ControlledCore
    {
        private readonly string _relayHost;
        private readonly int _relayPort;
        private readonly string _code;   // verification code
        private TcpClient _client;
        private NetworkStream _stream;
        private readonly object _writeLock = new object();
        private readonly ScreenCapturer _cap = new ScreenCapturer();
        private readonly InputSimulator _input = new InputSimulator();
        private readonly FileService _files = new FileService();
        private FileStream _putStream;
        private string _putPath;                         // 上传中的目标路径，取消时删除
        private readonly ManualResetEventSlim _sendGate = new ManualResetEventSlim(true);
        private volatile bool _sendCancelled;            // 控制端取消了下载
        private Rectangle[] _monitorBounds;
        private CancellationTokenSource _cts;          // main (user clicks "下线")
        private CancellationTokenSource _sessionCts;   // per-session (controller disconnects)
        private volatile bool _isLocked = false;        // screen locked flag
        private DateTime _lastReceived = DateTime.Now;  // for dead-connection detection
        private System.Threading.Timer _heartbeatTimer;  // periodic ping + timeout check
        private string _lastClipboard = null;            // last clipboard text sent/received
        private DateTime _lastClipCheck = DateTime.Now;  // throttle clipboard polling

        public event Action<string> Log;
        public event Action<string> Status;
        public event Action<string> IdAssigned;
        public event Action Disconnected;

        public ControlledCore(string relayHost, int relayPort, string code)
        {
            _relayHost = relayHost;
            _relayPort = relayPort;
            _code = code;
        }

        // Get a stable machine identifier from the Windows registry
        // (HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid). No file is created.
        private static string GetMachineId()
        {
            try
            {
                using (var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography"))
                {
                    if (key != null)
                    {
                        object val = key.GetValue("MachineGuid");
                        if (val != null) return val.ToString();
                    }
                }
            }
            catch { }
            return "machine-" + Environment.MachineName;
        }

        public async Task RunAsync()
        {
            _cts = new CancellationTokenSource();
            string mid = GetMachineId();
            string id = null;

            // Register system event handlers for lock/unlock and sleep/resume.
            // PE systems may not support these events - wrap in try/catch.
            try { SystemEvents.SessionSwitch += OnSessionSwitch; } catch { }
            try { SystemEvents.PowerModeChanged += OnPowerModeChanged; } catch { }

            // Outer loop: auto-reconnect after any disconnection.
            while (!_cts.IsCancellationRequested)
            {
                bool breakLoop = false;
                bool needDelay = false;
                try
                {
                    // Connect and register with machine ID + verification code.
                    _client = new TcpClient();
                    await _client.ConnectAsync(_relayHost, _relayPort);
                    EnableKeepAlive(_client);
                    _stream = _client.GetStream();
                    byte[] reg = Wire.BuildFrame(Wire.T_RELAY, Encoding.UTF8.GetBytes(
                        Json.Serialize(new { type = "register", role = "controlled", guid = mid, code = _code })));
                    _stream.Write(reg, 0, reg.Length);
                    _stream.Flush();

                    // Wait for "registered" with the server-assigned ID.
                    var f = await Wire.ReadFrameAsync(_stream);
                    if (f == null || f.Type != Wire.T_RELAY)
                    {
                        EmitStatus("中转服务器无响应, 3秒后重连...");
                        await Delay(3000);
                        continue;
                    }
                    var d = Json.Deserialize(Utf8(f.Payload));
                    string t = JsonValue.GetString(d, "type");
                    if (t == "registered")
                    {
                        id = JsonValue.GetString(d, "id");
                        var hId = IdAssigned; if (hId != null) hId(id);
                        EmitStatus("ID " + id + " 已就绪, 等待控制端连接...");
                    }
                    else if (t == "error")
                    {
                        EmitStatus("注册失败: " + JsonValue.GetString(d, "msg") + ", 3秒后重试...");
                        await Delay(3000);
                        continue;
                    }
                    else
                    {
                        EmitStatus("中转返回未知响应, 3秒后重连...");
                        await Delay(3000);
                        continue;
                    }

                    // Wait for "paired" when a controller connects.
                    var f2 = await Wire.ReadFrameAsync(_stream);
                    if (f2 == null)
                    {
                        EmitStatus("连接断开, 3秒后自动重连...");
                        await Delay(3000);
                        continue;
                    }
                    bool paired = false;
                    if (f2.Type == Wire.T_RELAY)
                    {
                        var d2 = Json.Deserialize(Utf8(f2.Payload));
                        if (JsonValue.GetString(d2, "type") == "paired")
                        {
                            EmitStatus("控制端已连接, ID " + id);
                            paired = true;
                        }
                    }
                    if (!paired)
                    {
                        EmitStatus("连接异常, 3秒后自动重连...");
                        await Delay(3000);
                        continue;
                    }

                    // --- Session in progress ---
                    _sessionCts = new CancellationTokenSource();
                    // Build monitor bounds array for input offset calculation.
                    var mBounds = new List<Rectangle>();
                    var mInfo = new List<object>();
                    for (int i = 0; i < _cap.MonitorCount; i++)
                    {
                        var b = _cap.GetMonitorBounds(i);
                        mBounds.Add(b);
                        mInfo.Add(new { x = b.X, y = b.Y, w = b.Width, h = b.Height });
                    }
                    _monitorBounds = mBounds.ToArray();
                    // Send HELLO with screen dimensions + machine name + monitor info.
                    Send(Wire.T_HELLO, J(new { screenW = _cap.Width, screenH = _cap.Height, name = Environment.MachineName, monitors = mInfo.ToArray() }));
                    // Start the screen-capture loop on a background task.
                    var screenTask = ScreenLoop(_sessionCts.Token);
                    // Start heartbeat timer: sends ping every 5s and checks for dead connections.
                    _lastReceived = DateTime.Now;
                    _heartbeatTimer = new System.Threading.Timer(HeartbeatTick, null, 5000, 5000);
                    // Run the command read loop until disconnect.
                    await ReadLoop();
                    // Session ended - stop heartbeat and screen capture, clean up.
                    if (_heartbeatTimer != null) { try { _heartbeatTimer.Dispose(); } catch { } _heartbeatTimer = null; }
                    try { _sessionCts.Cancel(); } catch { }
                    try { await screenTask; } catch { }
                    _sessionCts = null;

                    EmitStatus("会话结束, 重新上线 (ID " + id + ")...");
                    Cleanup();
                }
                catch (OperationCanceledException) { breakLoop = true; }
                catch (Exception ex)
                {
                    EmitStatus("连接断开: " + ex.Message + ", 3秒后自动重连...");
                    needDelay = true;
                }
                finally
                {
                    Cleanup();
                }

                if (breakLoop) break;
                if (needDelay)
                {
                    try { await Delay(3000); } catch { break; }
                }
            }

            // Unregister system event handlers.
            try { SystemEvents.SessionSwitch -= OnSessionSwitch; } catch { }
            try { SystemEvents.PowerModeChanged -= OnPowerModeChanged; } catch { }

            Cleanup();
            var hDisc = Disconnected; if (hDisc != null) hDisc();
        }

        // Delay that respects the main cancellation token.
        private async Task Delay(int ms)
        {
            await Task.Delay(ms, _cts.Token);
        }

        // Enable TCP keepalive to detect dead connections faster.
        private static void EnableKeepAlive(TcpClient client)
        {
            try
            {
                byte[] inValue = new byte[12];
                BitConverter.GetBytes(1).CopyTo(inValue, 0);     // enable
                BitConverter.GetBytes(10000).CopyTo(inValue, 4); // 10s idle before probe
                BitConverter.GetBytes(5000).CopyTo(inValue, 8);  // 5s between probes
                client.Client.IOControl(IOControlCode.KeepAliveValues, inValue, null);
            }
            catch { }
        }

        // Detect screen lock/unlock via Windows session events.
        private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionLock)
            {
                _isLocked = true;
                EmitStatus("屏幕已锁定");
                Send(Wire.T_STATUS, J(new { locked = true, msg = "屏幕已锁定" }));
            }
            else if (e.Reason == SessionSwitchReason.SessionUnlock)
            {
                _isLocked = false;
                EmitStatus("屏幕已解锁");
                Send(Wire.T_STATUS, J(new { locked = false, msg = "屏幕已解锁" }));
            }
        }

        // Detect sleep/resume: on resume, force reconnect because TCP is dead.
        private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume)
            {
                EmitStatus("从休眠恢复, 正在重连...");
                // Closing the stream/client will unblock ReadFrameAsync and
                // trigger the auto-reconnect loop in RunAsync.
                try { if (_stream != null) _stream.Close(); } catch { }
                try { if (_client != null) _client.Close(); } catch { }
            }
        }

        // Heartbeat: send periodic ping and detect dead connections.
        private void HeartbeatTick(object state)
        {
            try
            {
                Send(Wire.T_PING, null);
                // If no data received in 15 seconds, connection is dead.
                if ((DateTime.Now - _lastReceived).TotalSeconds > 15)
                {
                    EmitStatus("心跳超时, 连接已断开");
                    try { if (_stream != null) _stream.Close(); } catch { }
                    try { if (_client != null) _client.Close(); } catch { }
                }
            }
            catch { }
        }

        private async Task ReadLoop()
        {
            while (_cts != null && !_cts.IsCancellationRequested)
            {
                Frame f;
                try { f = await Wire.ReadFrameAsync(_stream); }
                catch { f = null; }
                if (f == null) { EmitStatus("控制端已断开"); break; }
                _lastReceived = DateTime.Now;

                try
                {
                    switch (f.Type)
                    {
                        case Wire.T_INPUT:
                            var d = Json.Deserialize(Utf8(f.Payload));
                            string kind = JsonValue.GetString(d, "kind");
                            if (kind == "mouse")
                            {
                                // Add monitor offset so coordinates are relative to virtual screen.
                                int monIdx = JsonValue.GetInt(d, "monitor");
                                if (_monitorBounds != null && monIdx >= 0 && monIdx < _monitorBounds.Length)
                                {
                                    d["x"] = JsonValue.GetInt(d, "x") + _monitorBounds[monIdx].X;
                                    d["y"] = JsonValue.GetInt(d, "y") + _monitorBounds[monIdx].Y;
                                }
                                _input.HandleMouse(d);
                            }
                            else if (kind == "key") _input.HandleKey(d);
                            break;
                        case Wire.T_FILE_REQ:
                            HandleFileReq(Json.Deserialize(Utf8(f.Payload)));
                            break;
                        case Wire.T_FILE_DATA:
                            if (_putStream != null) _putStream.Write(f.Payload, 0, f.Payload.Length);
                            break;
                        case Wire.T_FILE_CTL:
                            HandleFileCtl(Json.Deserialize(Utf8(f.Payload)));
                            break;
                        case Wire.T_PING:
                            Send(Wire.T_PONG, null);
                            break;
                        case Wire.T_PONG:
                            // Response to our heartbeat ping - connection is alive.
                            break;
                        case Wire.T_CLIPBOARD:
                            {
                                var cd = Json.Deserialize(Utf8(f.Payload));
                                string clipText = JsonValue.GetString(cd, "text");
                                if (clipText == null) clipText = "";
                                _lastClipboard = clipText;  // prevent feedback loop
                                ClipboardHelper.SetText(clipText);
                            }
                            break;
                        case Wire.T_CLOSE:
                            EmitStatus("控制端结束了会话");
                            return;
                    }
                }
                catch (Exception ex) { Emit("处理消息异常: " + ex.Message); }
            }
        }

        private void HandleFileReq(Dictionary<string, object> d)
        {
            string op = JsonValue.GetString(d, "op");
            string path = JsonValue.GetString(d, "path");
            int id = JsonValue.GetInt(d, "id");
            try
            {
                if (op == "list")
                {
                    var entries = _files.List(path);
                    Send(Wire.T_FILE_RES, J(new { id, ok = true, entries }));
                }
                else if (op == "mkdir")
                {
                    _files.Mkdir(path);
                    Send(Wire.T_FILE_RES, J(new { id, ok = true }));
                }
                else if (op == "del")
                {
                    _files.Delete(path);
                    Send(Wire.T_FILE_RES, J(new { id, ok = true }));
                }
                else if (op == "get")
                {
                    FileStream fs = _files.OpenRead(path);
                    long len = fs.Length;
                    _sendCancelled = false;
                    _sendGate.Set();
                    Send(Wire.T_FILE_RES, J(new { id, ok = true, size = len }));

                    // 大文件放到后台线程发送，否则会阻塞消息循环，被控端在传输期间完全卡死
                    Task.Run(() =>
                    {
                        try
                        {
                            bool cancelled = false;
                            using (fs)
                            {
                                byte[] buf = new byte[65536];
                                int n;
                                while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                                {
                                    // 暂停点：控制端点暂停时在这里等待
                                    while (!_sendGate.Wait(200))
                                        if (_sendCancelled) break;
                                    if (_sendCancelled) { cancelled = true; break; }

                                    byte[] chunk = new byte[n];
                                    Buffer.BlockCopy(buf, 0, chunk, 0, n);
                                    Send(Wire.T_FILE_DATA, chunk);
                                }
                            }
                            Send(Wire.T_FILE_RES, J(new { id, done = true, cancelled }));
                        }
                        catch (Exception ex)
                        {
                            try { fs.Dispose(); } catch { }
                            try { Send(Wire.T_FILE_RES, J(new { id, ok = false, msg = ex.Message })); } catch { }
                        }
                    });
                }
                else if (op == "put")
                {
                    if (_putStream != null) { try { _putStream.Dispose(); } catch { } }
                    _putPath = path;
                    _putStream = _files.OpenWrite(path);
                    Send(Wire.T_FILE_RES, J(new { id, ok = true, ready = true }));
                }
                else if (op == "put-end")
                {
                    if (_putStream != null)
                    {
                        try { _putStream.Flush(); _putStream.Dispose(); } catch { }
                        _putStream = null;
                    }
                    _putPath = null;
                    Send(Wire.T_FILE_RES, J(new { id, ok = true }));
                }
                else
                {
                    Send(Wire.T_FILE_RES, J(new { id, ok = false, msg = "未知操作: " + op }));
                }
            }
            catch (Exception ex)
            {
                try { Send(Wire.T_FILE_RES, J(new { id, ok = false, msg = ex.Message })); } catch { }
            }
        }

        // 控制端对正在进行的传输发出 pause / resume / cancel
        private void HandleFileCtl(Dictionary<string, object> d)
        {
            if (d == null) return;
            string action = JsonValue.GetString(d, "action");
            if (action == "pause")
            {
                _sendGate.Reset();
            }
            else if (action == "resume")
            {
                _sendGate.Set();
            }
            else if (action == "cancel")
            {
                // 中断下载：发送线程会看到标志位并退出
                _sendCancelled = true;
                _sendGate.Set();

                // 中断上传：关闭并删除未写完的远端文件
                var ps = _putStream;
                string p = _putPath;
                _putStream = null;
                _putPath = null;
                if (ps != null) { try { ps.Dispose(); } catch { } }
                if (!string.IsNullOrEmpty(p))
                {
                    try { _files.Delete(p); } catch { }
                }
            }
        }

        private async Task ScreenLoop(CancellationToken token)
        {
            int quality = 60;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    int totalSize = 0;
                    int count = _cap.MonitorCount;
                    bool likelyLocked = true;  // assume locked until we see a non-trivial frame
                    for (int i = 0; i < count; i++)
                    {
                        byte[] jpg = _cap.CaptureJpeg(i, quality);
                        if (jpg != null && jpg.Length > 0)
                        {
                            // All-black screens compress to very small JPEGs (< 1 KB).
                            if (jpg.Length > 1000) likelyLocked = false;

                            totalSize += jpg.Length;
                            // Prepend 1-byte monitor index to the JPEG payload.
                            byte[] payload = new byte[1 + jpg.Length];
                            payload[0] = (byte)i;
                            Buffer.BlockCopy(jpg, 0, payload, 1, jpg.Length);
                            Send(Wire.T_SCREEN, payload);
                        }
                    }

                    // Lock/unlock detection via all-black fallback.
                    // Continue capturing even when locked so the controller can send input.
                    if (likelyLocked && !_isLocked)
                    {
                        _isLocked = true;
                        EmitStatus("检测到屏幕已锁定");
                        Send(Wire.T_STATUS, J(new { locked = true, msg = "屏幕已锁定" }));
                    }
                    else if (!likelyLocked && _isLocked)
                    {
                        _isLocked = false;
                        EmitStatus("检测到屏幕已解锁");
                        Send(Wire.T_STATUS, J(new { locked = false, msg = "屏幕已解锁" }));
                    }

                    if (totalSize > 200 * 1024) quality = Math.Max(20, quality - 5);
                    else if (totalSize < 60 * 1024) quality = Math.Min(85, quality + 3);

                    // Clipboard sync: poll local clipboard every ~1s, send if changed.
                    if ((DateTime.Now - _lastClipCheck).TotalSeconds >= 1)
                    {
                        _lastClipCheck = DateTime.Now;
                        try
                        {
                            string clip = ClipboardHelper.GetText();
                            if (clip != _lastClipboard)
                            {
                                _lastClipboard = clip;
                                Send(Wire.T_CLIPBOARD, J(new { text = clip ?? "" }));
                            }
                        }
                        catch { }
                    }
                }
                catch { }
                try { await Task.Delay(80, token); } catch { }
            }
        }

        // Serialized write so the screen loop and the read loop can't interleave frames.
        private void Send(byte type, byte[] payload)
        {
            try
            {
                byte[] frame = Wire.BuildFrame(type, payload);
                lock (_writeLock)
                {
                    if (_stream != null && _client != null && _client.Connected)
                    {
                        _stream.Write(frame, 0, frame.Length);
                        _stream.Flush();
                    }
                }
            }
            catch { }
        }

        public void Stop()
        {
            try { if (_sessionCts != null) _sessionCts.Cancel(); } catch { }
            try { if (_cts != null) _cts.Cancel(); } catch { }
            Cleanup();
        }

        private void Cleanup()
        {
            if (_putStream != null) { try { _putStream.Dispose(); } catch { } _putStream = null; }
            try { if (_stream != null) _stream.Close(); } catch { }
            try { if (_client != null) _client.Close(); } catch { }
        }

        private byte[] J(object obj) { return Encoding.UTF8.GetBytes(Json.Serialize(obj)); }
        private static string Utf8(byte[] b) { return Encoding.UTF8.GetString(b, 0, b.Length); }

        private void Emit(string s) { var h = Log; if (h != null) h(s); }
        private void EmitStatus(string s) { var h = Status; if (h != null) h(s); }
    }
}
