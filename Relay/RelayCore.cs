using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using RemoteTool.Common;

namespace RemoteTool.Relay
{
    // A pending controlled connection waiting to be paired with a controller.
    internal class Entry
    {
        public TcpClient Client;
        public NetworkStream Stream;
        public TaskCompletionSource<bool> PairedTcs;
        public string Code;   // verification code
    }

    // The relay server: accepts TCP connections, pairs controlled <-> controller
    // by ID, then splices the two streams byte-for-byte so the two endpoints can
    // speak their end-to-end protocol through the relay without the relay
    // understanding it.
    internal class RelayCore
    {
        private readonly int _port;
        private TcpListener _listener;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly ConcurrentDictionary<string, Entry> _pending =
            new ConcurrentDictionary<string, Entry>();

        // GUID → ID mapping (persistent across server restarts).
        private static readonly string MapFile =
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "id_map.txt");
        private readonly Dictionary<string, string> _idMap = new Dictionary<string, string>();
        private readonly object _mapLock = new object();
        private readonly Random _rnd = new Random();

        public int Connections;      // current client connections
        public int Pairings;         // total successful pairings
        public int ActivePairs;      // currently active paired sessions

        public event Action<string> Log;

        public RelayCore(int port) { _port = port; }

        public void Start()
        {
            LoadIdMap();
            _listener = new TcpListener(IPAddress.Any, _port);
            _listener.Start();
            Emit("中转服务器已启动, 端口 " + _port + "  (已加载 " + _idMap.Count + " 个ID映射)");
            Task.Run(() => AcceptLoop());
        }

        public void Stop()
        {
            try { _cts.Cancel(); _listener.Stop(); } catch { }
            foreach (var e in _pending.Values) { try { e.Client.Close(); } catch { } }
            _pending.Clear();
            Emit("中转服务器已停止");
        }

        private async Task AcceptLoop()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient c;
                try { c = await _listener.AcceptTcpClientAsync(); }
                catch { break; }
                Interlocked.Increment(ref Connections);
                HandleClient(c);
            }
        }

        private static async Task SendRelayJson(NetworkStream s, object obj)
        {
            byte[] json = Encoding.UTF8.GetBytes(Json.Serialize(obj));
            await Wire.WriteFrameAsync(s, Wire.T_RELAY, json);
        }

        private async Task HandleClient(TcpClient c)
        {
            try
            {
                c.NoDelay = true;
                EnableKeepAlive(c);
                NetworkStream ns = c.GetStream();
                var f = await Wire.ReadFrameAsync(ns);
                if (f == null || f.Type != Wire.T_RELAY) { try { c.Close(); } catch { } return; }

                var d = Json.Deserialize(Encoding.UTF8.GetString(f.Payload, 0, f.Payload.Length));
                if (d == null) { try { c.Close(); } catch { } return; }
                string type = JsonValue.GetString(d, "type");
                string role = JsonValue.GetString(d, "role");
                if (type != "register") { try { c.Close(); } catch { } return; }

                if (role == "controlled")
                    await HandleControlled(c, ns, d);
                else if (role == "controller")
                    await HandleController(c, ns, d);
                else
                    try { c.Close(); } catch { }
            }
            catch { try { c.Close(); } catch { } }
            finally { Interlocked.Decrement(ref Connections); }
        }

        // Controlled side: client sends a persistent GUID. Server looks up or
        // assigns a fixed ID for that GUID, stores the verification code, waits
        // until a controller pairs (then hands the socket off) or the client
        // disconnects (then cleans up).
        private async Task HandleControlled(TcpClient c, NetworkStream ns, Dictionary<string, object> d)
        {
            string guid = JsonValue.GetString(d, "guid");
            string code = JsonValue.GetString(d, "code");
            if (string.IsNullOrEmpty(guid)) { try { c.Close(); } catch { } return; }

            // Look up or assign a fixed ID for this client GUID.
            string id;
            bool isNew = false;
            lock (_mapLock)
            {
                if (!_idMap.TryGetValue(guid, out id))
                {
                    id = GenerateUniqueId();
                    _idMap[guid] = id;
                    SaveIdMap();
                    isNew = true;
                }
            }

            // If the ID is already in _pending (e.g. client reconnecting after
            // a crash), close the old connection and replace it.
            Entry old;
            if (_pending.TryRemove(id, out old))
            {
                try { old.Client.Close(); } catch { }
                Emit("替换旧连接: " + id);
            }

            var entry = new Entry
            {
                Client = c,
                Stream = ns,
                PairedTcs = new TaskCompletionSource<bool>(),
                Code = code
            };
            _pending.TryAdd(id, entry);

            await SendRelayJson(ns, new { type = "registered", id = id });
            Emit("被控端上线: " + id + (isNew ? " (新分配)" : "") + "  来自 " + SafeRemote(c));

            while (true)
            {
                var done = await Task.WhenAny(entry.PairedTcs.Task, Task.Delay(500));
                if (entry.PairedTcs.Task.IsCompleted)
                    return; // paired -> controller owns the socket now, do NOT dispose

                try
                {
                    if (c.Client.Poll(0, SelectMode.SelectRead) && c.Available == 0)
                        break; // disconnected before pairing
                }
                catch { break; }
            }

            Entry removed;
            _pending.TryRemove(id, out removed);
            Emit("被控端离线: " + id);
            try { c.Close(); } catch { }
        }

        // Controller side: look up the target ID, verify the code, pair, splice.
        private async Task HandleController(TcpClient c, NetworkStream ns, Dictionary<string, object> d)
        {
            string target = JsonValue.GetString(d, "target");
            string code = JsonValue.GetString(d, "code");
            if (string.IsNullOrEmpty(target))
            {
                await SendRelayJson(ns, new { type = "error", msg = "未指定 ID" });
                try { c.Close(); } catch { }
                return;
            }

            Entry entry;
            if (!_pending.TryGetValue(target, out entry) || entry == null)
            {
                await SendRelayJson(ns, new { type = "error", msg = "ID 不存在或已下线" });
                Emit("控制端连接失败, ID 不存在: " + target + "  来自 " + SafeRemote(c));
                try { c.Close(); } catch { }
                return;
            }

            // Verify the code matches.
            if (!string.IsNullOrEmpty(entry.Code) && entry.Code != code)
            {
                await SendRelayJson(ns, new { type = "error", msg = "验证码错误" });
                Emit("验证码错误: " + target + "  来自 " + SafeRemote(c));
                try { c.Close(); } catch { }
                return;
            }

            // Atomically remove from pending.
            Entry removed;
            if (!_pending.TryRemove(target, out removed) || removed != entry)
            {
                await SendRelayJson(ns, new { type = "error", msg = "ID 已被其他连接配对" });
                try { c.Close(); } catch { }
                return;
            }

            entry.PairedTcs.TrySetResult(true); // tell the controlled task to hand off

            await SendRelayJson(ns, new { type = "paired", id = target });
            try { await SendRelayJson(entry.Stream, new { type = "paired", id = target }); }
            catch
            {
                try { c.Close(); } catch { }
                try { entry.Client.Close(); } catch { }
                return;
            }

            Interlocked.Increment(ref Pairings);
            Interlocked.Increment(ref ActivePairs);
            Emit("配对成功: " + target + "  " + SafeRemote(c) + " <-> " + SafeRemote(entry.Client));

            try
            {
                await Splice(ns, entry.Stream);
            }
            catch { }
            finally
            {
                Interlocked.Decrement(ref ActivePairs);
                try { c.Close(); } catch { }
                try { entry.Client.Close(); } catch { }
                Emit("会话结束: " + target);
            }
        }

        // Raw bidirectional byte pipe between two streams.
        private async Task Splice(Stream a, Stream b)
        {
            var t1 = Pipe(a, b);
            var t2 = Pipe(b, a);
            await Task.WhenAll(t1, t2);
        }

        private async Task Pipe(Stream src, Stream dst)
        {
            byte[] buf = new byte[16384];
            try
            {
                int n;
                while ((n = await src.ReadAsync(buf, 0, buf.Length)) > 0)
                {
                    await dst.WriteAsync(buf, 0, n);
                    await dst.FlushAsync();
                }
            }
            catch { }
            try { dst.Close(); } catch { }
        }

        private static string SafeRemote(TcpClient c)
        {
            try { return c.Client.RemoteEndPoint.ToString(); }
            catch { return "?"; }
        }

        // Enable TCP keepalive to detect dead connections faster.
        private static void EnableKeepAlive(TcpClient client)
        {
            try
            {
                byte[] inValue = new byte[12];
                BitConverter.GetBytes(1).CopyTo(inValue, 0);
                BitConverter.GetBytes(10000).CopyTo(inValue, 4);
                BitConverter.GetBytes(5000).CopyTo(inValue, 8);
                client.Client.IOControl(IOControlCode.KeepAliveValues, inValue, null);
            }
            catch { }
        }

        // Generate a 6-digit ID not currently in _pending or _idMap.
        private string GenerateUniqueId()
        {
            for (int i = 0; i < 100; i++)
            {
                string id = _rnd.Next(100000, 1000000).ToString();
                if (!_pending.ContainsKey(id))
                {
                    bool inMap = false;
                    lock (_mapLock) { inMap = _idMap.ContainsValue(id); }
                    if (!inMap) return id;
                }
            }
            return _rnd.Next(100000, 1000000).ToString();
        }

        // Load the GUID→ID mapping from file (one "GUID=ID" per line).
        private void LoadIdMap()
        {
            lock (_mapLock)
            {
                _idMap.Clear();
                try
                {
                    foreach (string line in File.ReadAllLines(MapFile))
                    {
                        int eq = line.IndexOf('=');
                        if (eq > 0 && eq < line.Length - 1)
                        {
                            string g = line.Substring(0, eq);
                            string i = line.Substring(eq + 1);
                            if (!string.IsNullOrEmpty(g) && !string.IsNullOrEmpty(i))
                                _idMap[g] = i;
                        }
                    }
                }
                catch { }
            }
        }

        // Save the GUID→ID mapping to file.
        private void SaveIdMap()
        {
            try
            {
                var lines = new List<string>();
                foreach (var kv in _idMap)
                    lines.Add(kv.Key + "=" + kv.Value);
                File.WriteAllLines(MapFile, lines);
            }
            catch { }
        }

        private void Emit(string s)
        {
            var h = Log;
            if (h != null) h(s);
        }
    }
}
