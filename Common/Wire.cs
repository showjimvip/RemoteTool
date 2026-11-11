using System;
using System.IO;
using System.Threading.Tasks;

namespace RemoteTool.Common
{
    // One unified length-prefixed framing used both for relay control messages
    // and for the end-to-end (controlled <-> controller) protocol tunneled
    // through the relay's raw byte pipe.
    //
    // Frame layout:  [4-byte big-endian length][1-byte type][payload]
    //   length counts (type + payload), so total wire bytes = 4 + length.
    internal class Frame
    {
        public byte Type;
        public byte[] Payload;
    }

    internal static class Wire
    {
        // ---- end-to-end message types ----
        public const byte T_HELLO     = 0x01; // controlled -> controller : JSON {screenW,screenH,name}
        public const byte T_SCREEN    = 0x02; // controlled -> controller : JPEG bytes
        public const byte T_INPUT     = 0x03; // controller -> controlled : JSON input event
        public const byte T_FILE_REQ  = 0x04; // controller -> controlled : JSON file op
        public const byte T_FILE_RES  = 0x05; // controlled -> controller : JSON file result
        public const byte T_FILE_DATA = 0x06; // either direction : raw chunk
        public const byte T_PING      = 0x07;
        public const byte T_PONG      = 0x08;
        public const byte T_CLOSE     = 0x09;
        public const byte T_STATUS    = 0x0A; // controlled -> controller : JSON {locked, msg}
        public const byte T_CLIPBOARD = 0x0B; // either direction : JSON {text}
        public const byte T_FILE_CTL  = 0x0C; // controller -> controlled : JSON {id, action:pause|resume|cancel}

        // ---- relay control message type ----
        public const byte T_RELAY     = 0x80; // JSON: register/registered/paired/busy/error

        public const int MaxFrame = 64 * 1024 * 1024; // 64 MB sanity guard

        // Builds a fully-assembled frame byte array (header + type + payload).
        public static byte[] BuildFrame(byte type, byte[] payload)
        {
            int plen = (payload == null) ? 0 : payload.Length;
            int total = 1 + plen; // type byte + payload
            byte[] f = new byte[4 + total];
            f[0] = (byte)((total >> 24) & 0xFF);
            f[1] = (byte)((total >> 16) & 0xFF);
            f[2] = (byte)((total >> 8) & 0xFF);
            f[3] = (byte)(total & 0xFF);
            f[4] = type;
            if (plen > 0)
                Buffer.BlockCopy(payload, 0, f, 5, plen);
            return f;
        }

        // Writes a frame synchronously (caller serializes via its own lock).
        public static void WriteFrame(Stream s, byte type, byte[] payload)
        {
            byte[] f = BuildFrame(type, payload);
            s.Write(f, 0, f.Length);
            s.Flush();
        }

        public static async Task WriteFrameAsync(Stream s, byte type, byte[] payload)
        {
            byte[] f = BuildFrame(type, payload);
            await s.WriteAsync(f, 0, f.Length);
            await s.FlushAsync();
        }

        // Returns null when the stream ends (disconnect).
        public static async Task<Frame> ReadFrameAsync(Stream s)
        {
            byte[] header = await ReadExactAsync(s, 4);
            if (header == null) return null;
            int total = (header[0] << 24) | (header[1] << 16) | (header[2] << 8) | header[3];
            if (total < 1 || total > MaxFrame) return null;
            byte[] body = await ReadExactAsync(s, total);
            if (body == null) return null;
            var f = new Frame();
            f.Type = body[0];
            f.Payload = new byte[body.Length - 1];
            if (f.Payload.Length > 0)
                Buffer.BlockCopy(body, 1, f.Payload, 0, f.Payload.Length);
            return f;
        }

        public static async Task<byte[]> ReadExactAsync(Stream s, int count)
        {
            byte[] buf = new byte[count];
            int read = 0;
            while (read < count)
            {
                int n = await s.ReadAsync(buf, read, count - read);
                if (n == 0) return null;
                read += n;
            }
            return buf;
        }
    }
}
