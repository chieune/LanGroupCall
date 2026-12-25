using System;
using System.Collections.Generic;
using System.IO;
using LanGroupCall.Shared;

namespace LanGroupCall.Server
{
    public class UserRecord
    {
        public string name { get; set; }
        public string password { get; set; }
        public string role { get; set; }   // "operator" | "user"
    }

    public class ServerConfig
    {
        public int signalingPort { get; set; }
        public int audioPort { get; set; }
        public List<UserRecord> users { get; set; }
    }

    /// <summary>server.json: danh sách user + cổng. Mật khẩu plain text theo yêu cầu (mạng nội bộ).</summary>
    public sealed class UserStore
    {
        public const string RoleOperator = "operator";
        public const string RoleUser = "user";

        public ServerConfig Cfg { get; private set; }
        public string Path { get; private set; }

        public UserStore(string path)
        {
            Path = path;
            Load();
        }

        public void Load()
        {
            try { if (File.Exists(Path)) Cfg = Json.Read<ServerConfig>(File.ReadAllText(Path)); }
            catch { Cfg = null; }

            if (Cfg == null) Cfg = new ServerConfig();
            if (Cfg.users == null) Cfg.users = new List<UserRecord>();
            if (Cfg.signalingPort == 0) Cfg.signalingPort = P.SignalingPort;
            if (Cfg.audioPort == 0) Cfg.audioPort = P.AudioPort;
            if (Cfg.users.Count == 0)
            {
                Cfg.users.Add(new UserRecord { name = "admin", password = "123456", role = RoleOperator });
                Cfg.users.Add(new UserRecord { name = "user1", password = "123456", role = RoleUser });
            }
            Save();
        }

        public void Save()
        {
            try { File.WriteAllText(Path, Json.Write(Cfg)); } catch { }
        }

        public UserRecord Find(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            return Cfg.users.Find(u => string.Equals(u.name, name, StringComparison.OrdinalIgnoreCase));
        }

        public bool Add(UserRecord rec, out string err)
        {
            err = null;
            if (string.IsNullOrWhiteSpace(rec.name)) { err = "Tên không được trống"; return false; }
            if (Find(rec.name) != null) { err = "Tên đã tồn tại"; return false; }
            if (string.IsNullOrEmpty(rec.password)) { err = "Mật khẩu không được trống"; return false; }
            if (rec.role != RoleOperator) rec.role = RoleUser;
            Cfg.users.Add(rec);
            Save();
            return true;
        }

        public bool Update(string oldName, UserRecord rec, out string err)
        {
            err = null;
            var cur = Find(oldName);
            if (cur == null) { err = "Không tìm thấy user"; return false; }
            if (!string.Equals(oldName, rec.name, StringComparison.OrdinalIgnoreCase) && Find(rec.name) != null)
            { err = "Tên đã tồn tại"; return false; }
            if (string.IsNullOrWhiteSpace(rec.name)) { err = "Tên không được trống"; return false; }
            if (string.IsNullOrEmpty(rec.password)) { err = "Mật khẩu không được trống"; return false; }
            cur.name = rec.name;
            cur.password = rec.password;
            cur.role = rec.role == RoleOperator ? RoleOperator : RoleUser;
            Save();
            return true;
        }

        public bool Remove(string name)
        {
            var cur = Find(name);
            if (cur == null) return false;
            Cfg.users.Remove(cur);
            Save();
            return true;
        }
    }
}
