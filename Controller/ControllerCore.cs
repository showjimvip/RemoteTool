using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RemoteTool.Common;

namespace RemoteTool.Controller
{
    // Controller endpoint: connects to the relay, pairs with a controlled
    // machine by ID, then renders the remote screen, sends input and performs
    // file operations over the end-to-end protocol.
    internal class ControllerCore
    {
        private TcpClient _client;
        private NetworkStream _stream;
        private readonly object _writeLock = new object();
        private DateTime _lastReceived = DateTime.Now;
        private System.Threading.Timer _heartbeatTimer;

        public int ScreenW, ScreenH;
        public string MachineName;
        public int MonitorCount = 1;
        public int[] MonitorW = new int[0];
        public int[] MonitorH = new int[0];

        // file-op correlation state (ops are serialized via _opSem)
        private readonly SemaphoreSlim _opSem = new SemaphoreSlim(1, 1);
        private int _nextId = 1;
        private volatile int _curId = -1;
        private TaskCompletionSource<Dictionary<string, object>> _resTcs;
        private TaskCompletionSource<bool> _readyTcs;
        private FileStream _getStream;
        private string _getSavePath;
        private long _getTotal, _getGot;

        // transfer pause / cancel state
        private readonly ManualResetEventSlim _resumeGate = new ManualResetEventSlim(true);
        private volatile bool _cancelRequested;
        private volatile bool _pauseRequested;
        private volatile int _transferId = -1;

        public bool Transferring { get { return _transferId >= 0; } }
        public bool Paused { get { return _pauseRequested; } }

        /// <summary>Pause the running transfer. Data already in flight still lands.</summary>
        public void PauseTransfer()
        {
            if (_transferId < 0 || _pauseRequested) return;
            _pauseRequested = true;
            _resumeGate.Reset();
            Send(Wire.T_FILE_CTL, J(new { id = _transferId, action = "pause" }));
        }

        public void ResumeTransfer()
        {
            if (_transferId < 0 || !_pauseRequested) return;
            _pauseRequested = false;
            _resumeGate.Set();
            Send(Wire.T_FILE_CTL, J(new { id = _transferId, action = "resume" }));
        }

        /// <summary>Abort the running transfer; the partially written file is deleted on both ends.</summary>
        public void CancelTransfer()
        {
            if (_transferId < 0) return;
            _cancelRequested = true;
            _pauseRequested = false;
            _resumeGate.Set();
            try { Send(Wire.T_FILE_CTL, J(new { id = _transferId, action = "cancel" })); } catch { }
            // 立即结束等待，避免被控端未响应时永远卡住
            var t = _resTcs;
            if (t != null) t.TrySetResult(Cancelled());
        }

        public event Action HelloReceived;
        public event Action<int, byte[]> ScreenReceived;  // monitorIndex, jpg
        public event Action Disconnected;
        public event Action<string> Status;
        public event Action<long, long> DownloadProgress;
        public event Action<long, long> UploadProgress;
        public event Action<bool, string> LockStatusChanged;  // isLocked, message
        public event Action<string> ClipboardReceived;  // clipboard text from remote

        // 进度事件限流：大文件每秒会产生上千次回调，全部转发到 UI 线程会卡死界面
        private long _lastProgTick;

        private void ReportProgress(Action<long, long> handler, long done, long total)
        {
            if (handler == null) return;
            long now = Environment.TickCount64;
            if (done < total && now - _lastProgTick < 100) return;
            _lastProgTick = now;
            handler(done, total);
        }

        public async Task<bool> ConnectAsync(string host, int port, string targetId, string code)
        {
            _client = new TcpClient();
            // Connect with a 10-second timeout so the UI doesn't hang forever.
            try
            {
                var connectTask = _client.ConnectAsync(host, port);
                if (await Task.WhenAny(connectTask, Task.Delay(10000)) != connectTask)
                {
                    EmitStatus("连接中转服务器超时");
                    try { _client.Close(); } catch { }
                    return false;
                }
                await connectTask; // propagate any connection error
            }
            catch (Exception ex)
            {
                EmitStatus("连接失败: " + ex.Message);
                try { _client.Close(); } catch { }
                return false;
            }
            // Enable TCP keepalive to detect dead connections.
            try
            {
                byte[] inValue = new byte[12];
                BitConverter.GetBytes(1).CopyTo(inValue, 0);
                BitConverter.GetBytes(10000).CopyTo(inValue, 4);
                BitConverter.GetBytes(5000).CopyTo(inValue, 8);
                _client.Client.IOControl(IOControlCode.KeepAliveValues, inValue, null);
            }
            catch { }
            _stream = _client.GetStream();
            byte[] reg = Wire.BuildFrame(Wire.T_RELAY, Encoding.UTF8.GetBytes(
                Json.Serialize(new { type = "register", role = "controller", target = targetId, code = code })));
            _stream.Write(reg, 0, reg.Length);
            _stream.Flush();

            // Wait for relay response with a 10-second timeout.
            var readTask = Wire.ReadFrameAsync(_stream);
            if (await Task.WhenAny(readTask, Task.Delay(10000)) != readTask)
            {
                EmitStatus("中转服务器响应超时");
                try { _stream.Close(); } catch { }
                try { _client.Close(); } catch { }
                return false;
            }
            var f = await readTask;
            if (f == null || f.Type != Wire.T_RELAY) { EmitStatus("中转服务器断开"); return false; }
            var d = Json.Deserialize(Utf8(f.Payload));
            string t = JsonValue.GetString(d, "type");
            if (t == "error") { EmitStatus("连接失败: " + JsonValue.GetString(d, "msg")); return false; }
            if (t != "paired") { EmitStatus("中转返回未知响应"); return false; }
            EmitStatus("已配对, 正在接收远端画面...");
            // Start heartbeat: sends ping every 5s and detects dead connections.
            _lastReceived = DateTime.Now;
            _heartbeatTimer = new System.Threading.Timer(HeartbeatTick, null, 5000, 5000);
            ReadLoop();
            return true;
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
            try
            {
                while (true)
                {
                    var f = await Wire.ReadFrameAsync(_stream);
                    if (f == null) { EmitStatus("与远端断开"); break; }
                    _lastReceived = DateTime.Now;
                    try
                    {
                        switch (f.Type)
                        {
                            case Wire.T_HELLO:
                                {
                                    var d = Json.Deserialize(Utf8(f.Payload));
                                    ScreenW = JsonValue.GetInt(d, "screenW");
                                    ScreenH = JsonValue.GetInt(d, "screenH");
                                    MachineName = JsonValue.GetString(d, "name");
                                    // Parse monitor info array — handle object[], ArrayList, List<object>, etc.
                                    object monObj;
                                    if (d != null && d.TryGetValue("monitors", out monObj) && monObj is System.Collections.IEnumerable)
                                    {
                                        var monList = new List<Dictionary<string, object>>();
                                        foreach (var o in (System.Collections.IEnumerable)monObj)
                                        {
                                            var md = o as Dictionary<string, object>;
                                            if (md != null) monList.Add(md);
                                        }
                                        if (monList.Count > 0)
                                        {
                                            MonitorCount = monList.Count;
                                            MonitorW = new int[monList.Count];
                                            MonitorH = new int[monList.Count];
                                            for (int i = 0; i < monList.Count; i++)
                                            {
                                                MonitorW[i] = JsonValue.GetInt(monList[i], "w");
                                                MonitorH[i] = JsonValue.GetInt(monList[i], "h");
                                            }
                                        }
                                    }
                                    var h = HelloReceived; if (h != null) h();
                                }
                                break;
                            case Wire.T_SCREEN:
                                {
                                    var h = ScreenReceived;
                                    if (h != null && f.Payload != null && f.Payload.Length > 1)
                                    {
                                        int monIdx = f.Payload[0];
                                        byte[] jpg = new byte[f.Payload.Length - 1];
                                        Buffer.BlockCopy(f.Payload, 1, jpg, 0, jpg.Length);
                                        h(monIdx, jpg);
                                    }
                                }
                                break;
                            case Wire.T_FILE_RES:
                                HandleFileRes(Json.Deserialize(Utf8(f.Payload)));
                                break;
                            case Wire.T_FILE_DATA:
                                if (_getStream != null)
                                {
                                    _getStream.Write(f.Payload, 0, f.Payload.Length);
                                    _getGot += f.Payload.Length;
                                    ReportProgress(DownloadProgress, _getGot, _getTotal);
                                }
                                break;
                            case Wire.T_PONG:
                                break;
                            case Wire.T_PING:
                                Send(Wire.T_PONG, null);
                                break;
                            case Wire.T_CLIPBOARD:
                                {
                                    var d = Json.Deserialize(Utf8(f.Payload));
                                    string text = JsonValue.GetString(d, "text");
                                    if (text == null) text = "";
                                    var h = ClipboardReceived; if (h != null) h(text);
                                }
                                break;
                            case Wire.T_STATUS:
                                {
                                    var d = Json.Deserialize(Utf8(f.Payload));
                                    bool locked = JsonValue.GetBool(d, "locked");
                                    string msg = JsonValue.GetString(d, "msg");
                                    if (string.IsNullOrEmpty(msg)) msg = locked ? "屏幕已锁定" : "屏幕已解锁";
                                    var h = LockStatusChanged; if (h != null) h(locked, msg);
                                }
                                break;
                            case Wire.T_CLOSE:
                                EmitStatus("远端结束了会话");
                                return;
                        }
                    }
                    catch (Exception ex) { EmitStatus("处理异常: " + ex.Message); }
                }
            }
            catch { }
            finally
            {
                if (_heartbeatTimer != null) { try { _heartbeatTimer.Dispose(); } catch { } _heartbeatTimer = null; }
                var h = Disconnected; if (h != null) h();
            }
        }

        private void HandleFileRes(Dictionary<string, object> d)
        {
            int id = JsonValue.GetInt(d, "id");
            if (id != _curId) return; // stale
            bool done = JsonValue.GetBool(d, "done");
            bool ready = JsonValue.GetBool(d, "ready");

            if (done)
            {
                if (_getStream != null) { try { _getStream.Flush(); _getStream.Dispose(); } catch { } _getStream = null; }
                _getSavePath = null;
                var t = _resTcs; _resTcs = null; _curId = -1;
                if (t != null) t.TrySetResult(d);
                return;
            }
            if (ready)
            {
                var t = _readyTcs; _readyTcs = null;
                if (t != null) t.TrySetResult(true);
                return;
            }
            bool ok = JsonValue.GetBool(d, "ok");
            if (!ok)
            {
                if (_getStream != null) { try { _getStream.Dispose(); } catch { } _getStream = null; }
                _getSavePath = null;
                var t = _resTcs; _resTcs = null; _curId = -1;
                if (t != null) t.TrySetResult(d);
                return;
            }
            // ok initial response
            if (_getSavePath != null)
            {
                _getTotal = JsonValue.GetLong(d, "size");
                _getGot = 0;
                try { _getStream = new FileStream(_getSavePath, FileMode.Create, FileAccess.Write); }
                catch (Exception ex)
                {
                    var t = _resTcs; _resTcs = null; _curId = -1; _getSavePath = null;
                    if (t != null) t.TrySetException(ex);
                }
                return;
            }
            // list / mkdir / del / put-end : final single response
            var t2 = _resTcs; _resTcs = null; _curId = -1;
            if (t2 != null) t2.TrySetResult(d);
        }

        // ---- input ----
        public void SendMouse(string action, int x, int y, string button, int delta, int monitor)
        {
            Send(Wire.T_INPUT, J(new { kind = "mouse", action, x, y, button, delta, monitor }));
        }
        public void SendKey(string action, string code, string key, int vk)
        {
            Send(Wire.T_INPUT, J(new { kind = "key", action, code, key, vk }));
        }

        // ---- clipboard ----
        public void SendClipboard(string text)
        {
            Send(Wire.T_CLIPBOARD, J(new { text = text ?? "" }));
        }

        // ---- file ops (serialized) ----
        public async Task<Dictionary<string, object>> ListAsync(string path)
        {
            await _opSem.WaitAsync();
            try
            {
                int id = _nextId++;
                _curId = id; _resTcs = new TaskCompletionSource<Dictionary<string, object>>();
                Send(Wire.T_FILE_REQ, J(new { op = "list", path, id }));
                return await _resTcs.Task;
            }
            finally { _opSem.Release(); }
        }

        public async Task<Dictionary<string, object>> MkdirAsync(string path)
        {
            await _opSem.WaitAsync();
            try
            {
                int id = _nextId++;
                _curId = id; _resTcs = new TaskCompletionSource<Dictionary<string, object>>();
                Send(Wire.T_FILE_REQ, J(new { op = "mkdir", path, id }));
                return await _resTcs.Task;
            }
            finally { _opSem.Release(); }
        }

        public async Task<Dictionary<string, object>> DeleteAsync(string path)
        {
            await _opSem.WaitAsync();
            try
            {
                int id = _nextId++;
                _curId = id; _resTcs = new TaskCompletionSource<Dictionary<string, object>>();
                Send(Wire.T_FILE_REQ, J(new { op = "del", path, id }));
                return await _resTcs.Task;
            }
            finally { _opSem.Release(); }
        }

        public async Task<Dictionary<string, object>> DownloadAsync(string remotePath, string savePath)
        {
            await _opSem.WaitAsync();
            try
            {
                int id = _nextId++;
                _curId = id; _transferId = id;
                _cancelRequested = false; _pauseRequested = false; _resumeGate.Set();
                _resTcs = new TaskCompletionSource<Dictionary<string, object>>();
                _getSavePath = savePath; _getStream = null; _getTotal = 0; _getGot = 0;
                Send(Wire.T_FILE_REQ, J(new { op = "get", path = remotePath, id }));
                var res = await _resTcs.Task;

                if (_cancelRequested)
                {
                    // 取消：删掉本地未完成的文件
                    if (_getStream != null) { try { _getStream.Dispose(); } catch { } _getStream = null; }
                    _getSavePath = null;
                    try { if (File.Exists(savePath)) File.Delete(savePath); } catch { }
                }
                return res;
            }
            finally { _transferId = -1; _opSem.Release(); }
        }

        public async Task<Dictionary<string, object>> UploadAsync(string localPath, string remotePath)
        {
            await _opSem.WaitAsync();
            try
            {
                int id = _nextId++;
                _curId = id; _transferId = id;
                _cancelRequested = false; _pauseRequested = false; _resumeGate.Set();
                _readyTcs = new TaskCompletionSource<bool>();
                long size = new FileInfo(localPath).Length;
                Send(Wire.T_FILE_REQ, J(new { op = "put", path = remotePath, id, size }));
                await _readyTcs.Task; // wait until controlled is ready to receive

                if (_cancelRequested)
                {
                    // 取消：通知被控端删除未完成的文件
                    try { Send(Wire.T_FILE_CTL, J(new { id, action = "cancel" })); } catch { }
                    return Cancelled();
                }

                // 大文件在 UI 线程上读写会卡死界面，放到后台线程发送
                await Task.Run(() =>
                {
                    long sent = 0;
                    using (var fs = File.OpenRead(localPath))
                    {
                        byte[] buf = new byte[65536];
                        int n;
                        while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                        {
                            if (_cancelRequested) return;
                            // 暂停点：等待用户点「继续」
                            while (!_resumeGate.Wait(200))
                                if (_cancelRequested) return;
                            if (_cancelRequested) return;

                            byte[] chunk = new byte[n];
                            Buffer.BlockCopy(buf, 0, chunk, 0, n);
                            Send(Wire.T_FILE_DATA, chunk);
                            sent += n;
                            ReportProgress(UploadProgress, sent, size);
                        }
                    }
                });

                if (_cancelRequested)
                {
                    // 被控端已在收到 cancel 时删除半截文件
                    return Cancelled();
                }

                int id2 = _nextId++;
                _curId = id2; _resTcs = new TaskCompletionSource<Dictionary<string, object>>();
                Send(Wire.T_FILE_REQ, J(new { op = "put-end", path = remotePath, id = id2 }));
                return await _resTcs.Task;
            }
            finally { _transferId = -1; _opSem.Release(); }
        }

        private static Dictionary<string, object> Cancelled()
        {
            return new Dictionary<string, object>
            {
                { "ok", false },
                { "cancelled", true },
                { "msg", "已取消" }
            };
        }

        public void Close()
        {
            if (_heartbeatTimer != null) { try { _heartbeatTimer.Dispose(); } catch { } _heartbeatTimer = null; }
            try { Send(Wire.T_CLOSE, null); } catch { }
            try { if (_stream != null) _stream.Close(); } catch { }
            try { if (_client != null) _client.Close(); } catch { }
        }

        private void Send(byte type, byte[] payload)
        {
            byte[] frame = Wire.BuildFrame(type, payload);
            lock (_writeLock)
            {
                _stream.Write(frame, 0, frame.Length);
                _stream.Flush();
            }
        }

        private byte[] J(object obj) { return Encoding.UTF8.GetBytes(Json.Serialize(obj)); }
        private static string Utf8(byte[] b) { return Encoding.UTF8.GetString(b, 0, b.Length); }
        private void EmitStatus(string s) { var h = Status; if (h != null) h(s); }
    }
}
