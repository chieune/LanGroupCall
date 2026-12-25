using System;
using System.IO;
using LanGroupCall.Shared;

namespace LanGroupCall.Client
{
    /// <summary>client.json — mật khẩu plain text theo yêu cầu (mạng nội bộ).</summary>
    public sealed class ClientConfig
    {
        public string username { get; set; } = "";
        public string password { get; set; } = "";
        public string host { get; set; } = "127.0.0.1";
        public int port { get; set; } = P.SignalingPort;

        public int micDeviceId { get; set; } = -1;
        public string micDevice { get; set; } = "";
        public int speakerDeviceId { get; set; } = -1;
        public string speakerDevice { get; set; } = "";

        public int sensitivity { get; set; } = 50;
        public bool dnr { get; set; } = true;

        public static ClientConfig Load()
        {
            var path = AppPaths.File("client.json");
            ClientConfig cfg = null;
            try { if (File.Exists(path)) cfg = Json.Read<ClientConfig>(File.ReadAllText(path)); }
            catch { }
            if (cfg == null) cfg = new ClientConfig();
            if (cfg.port <= 0) cfg.port = P.SignalingPort;
            if (cfg.sensitivity < 0 || cfg.sensitivity > 100) cfg.sensitivity = 50;
            return cfg;
        }

        public void Save()
        {
            try { File.WriteAllText(AppPaths.File("client.json"), Json.Write(this)); } catch { }
        }

        public bool HasLogin
        {
            get { return username.Length > 0 && password.Length > 0 && host.Length > 0 && port > 0; }
        }

        public bool HasAudioDevices
        {
            get { return micDeviceId >= 0 && speakerDeviceId >= 0; }
        }
    }
}
