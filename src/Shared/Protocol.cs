using System;

namespace LanGroupCall.Shared
{
    /// <summary>Hằng số giao thức dùng chung cho server và client (xem docs/DESIGN.md).</summary>
    public static class P
    {
        public const int SignalingPort = 47700;
        public const int AudioPort = 47701;

        public const int SampleRate = 8000;
        public const int FrameMs = 20;
        public const int SamplesPerFrame = SampleRate * FrameMs / 1000;   // 160
        public const int PcmBytes = SamplesPerFrame * 2;                  // 320
        public const int AudioHeaderBytes = 16;
        public const int MaxPayload = 1024;
        public const byte AudioVersion = 1;
        public const byte CodecPcm = 0;
        public const byte CodecOpus = 1;

        public const int CallTimeoutMs = 500;      // hạn kết nối cuộc gọi
        public const int HistoryDays = 3;
        public const string Group = "*";
        public const string RoleOperator = "operator";
        public const string RoleUser = "user";

        // client -> server
        public const string Login = "login";
        public const string ChatSend = "chat";
        public const string HistoryReq = "history";
        public const string Call = "call";
        public const string Hangup = "hangup";
        public const string Ping = "ping";
        public const string Settings = "settings";

        // server -> client
        public const string LoginOk = "loginOk";
        public const string LoginErr = "loginErr";
        public const string Users = "users";
        public const string CallStart = "callStart";
        public const string CallAdd = "callAdd";
        public const string CallEnd = "callEnd";
        public const string ChatMsg = "chat";
        public const string History = "history";
        public const string Pong = "pong";
        public const string SessionReset = "sessionReset";
        public const string Error = "error";
    }

    public class UserInfo
    {
        public string name { get; set; }
        public string role { get; set; }
        public bool online { get; set; }
    }

    public class ChatItem
    {
        public string from { get; set; }
        public string to { get; set; }
        public string text { get; set; }
        public long ts { get; set; }
    }

    /// <summary>Một message trên kênh TCP. Field null không được ghi ra JSON.</summary>
    public class Msg
    {
        public string t { get; set; }
        public string name { get; set; }
        public string pass { get; set; }
        public string role { get; set; }
        public string from { get; set; }
        public string to { get; set; }
        public string text { get; set; }
        public string callId { get; set; }
        public string reason { get; set; }
        public string msg { get; set; }
        public string mic { get; set; }
        public string speaker { get; set; }
        public long ts { get; set; }
        public int port { get; set; }
        public int clientId { get; set; }
        public long token { get; set; }
        public string[] members { get; set; }
        public UserInfo[] users { get; set; }
        public ChatItem[] items { get; set; }
        public bool online { get; set; }
    }

    public static class Proto
    {
        /// <summary>Giây Unix (UTC) — dùng chung cho ts chat và việc purge 3 ngày.</summary>
        public static long Now
        {
            get { return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds; }
        }

        /// <summary>07:00 kế tiếp sau <paramref name="now"/> (giờ máy).</summary>
        public static DateTime NextSevenAm(DateTime now)
        {
            var t = now.Date.AddHours(7);
            return t <= now ? t.AddDays(1) : t;
        }
    }

    /// <summary>Header nhị phân 16 byte của gói UDP audio.</summary>
    public static class AudioPacket
    {
        public static byte[] Build(byte codec, ushort seq, uint clientId, long token, byte[] payload, int payloadLen)
        {
            var pkt = new byte[P.AudioHeaderBytes + payloadLen];
            WriteHeader(pkt, codec, seq, clientId, token);
            if (payloadLen > 0) Buffer.BlockCopy(payload, 0, pkt, P.AudioHeaderBytes, payloadLen);
            return pkt;
        }

        public static void WriteHeader(byte[] buf, byte codec, ushort seq, uint clientId, long token)
        {
            buf[0] = P.AudioVersion;
            buf[1] = codec;
            buf[2] = (byte)(seq & 0xFF);
            buf[3] = (byte)(seq >> 8);
            buf[4] = (byte)clientId; buf[5] = (byte)(clientId >> 8);
            buf[6] = (byte)(clientId >> 16); buf[7] = (byte)(clientId >> 24);
            for (int i = 0; i < 8; i++) buf[8 + i] = (byte)(token >> (i * 8));
        }

        public static bool TryParse(byte[] buf, int len, out byte codec, out ushort seq, out uint clientId, out long token)
        {
            codec = 0; seq = 0; clientId = 0; token = 0;
            if (len < P.AudioHeaderBytes || buf[0] != P.AudioVersion) return false;
            codec = buf[1];
            seq = (ushort)(buf[2] | (buf[3] << 8));
            clientId = (uint)(buf[4] | (buf[5] << 8) | (buf[6] << 16) | (buf[7] << 24));
            long t = 0;
            for (int i = 0; i < 8; i++) t |= (long)buf[8 + i] << (i * 8);
            token = t;
            return true;
        }
    }
}
