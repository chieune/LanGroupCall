using System;
using System.Collections.Generic;
using System.IO;
using LanGroupCall.Shared;

namespace LanGroupCall.Server
{
    /// <summary>chat.json: lịch sử chat 3 ngày (giây Unix), purge khi nạp/ghi/lúc 07:00.</summary>
    public sealed class ChatStore
    {
        readonly List<ChatItem> _items = new List<ChatItem>();
        readonly object _lock = new object();
        readonly string _path;

        public ChatStore(string path) { _path = path; Load(); }

        public int Count { get { lock (_lock) return _items.Count; } }

        public void Load()
        {
            List<ChatItem> arr = null;
            try { if (File.Exists(_path)) arr = Json.Read<List<ChatItem>>(File.ReadAllText(_path)); }
            catch { }
            lock (_lock)
            {
                _items.Clear();
                if (arr != null) _items.AddRange(arr);
            }
            Purge();
        }

        public void Purge()
        {
            long cut = Proto.Now - P.HistoryDays * 86400L;
            lock (_lock) _items.RemoveAll(i => i.ts < cut);
        }

        public void Add(ChatItem item)
        {
            lock (_lock)
            {
                _items.Add(item);
                PurgeLocked();
            }
            Save();
        }

        void PurgeLocked()
        {
            long cut = Proto.Now - P.HistoryDays * 86400L;
            _items.RemoveAll(i => i.ts < cut);
        }

        public List<ChatItem> Conversation(string a, string b)
        {
            lock (_lock)
            {
                if (b == P.Group) return _items.FindAll(i => i.to == P.Group);
                return _items.FindAll(i =>
                    (string.Equals(i.from, a, StringComparison.OrdinalIgnoreCase) && string.Equals(i.to, b, StringComparison.OrdinalIgnoreCase)) ||
                    (string.Equals(i.from, b, StringComparison.OrdinalIgnoreCase) && string.Equals(i.to, a, StringComparison.OrdinalIgnoreCase)));
            }
        }

        public void Save()
        {
            string json;
            lock (_lock) json = Json.Write(_items.ToArray());
            try { File.WriteAllText(_path, json); } catch { }
        }
    }
}
