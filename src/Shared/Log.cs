using System;
using System.IO;
using System.Text;

namespace LanGroupCall.Shared
{
    /// <summary>Ghi log ra file text và phát sự kiện cho UI (realtime).</summary>
    public sealed class LogFile
    {
        readonly object _lock = new object();
        readonly Encoding _utf8 = new UTF8Encoding(false);

        public string Path { get; }

        /// <summary>Tự xoay vòng sang &lt;Path&gt;.old khi file vượt ngưỡng này (mặc định 2 MB).</summary>
        public long MaxBytes { get; set; }

        public event Action<string> Line;

        public LogFile(string path)
        {
            Path = path;
            MaxBytes = 2 * 1024 * 1024;
            try
            {
                var dir = System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            }
            catch { }
        }

        public void Write(string text)
        {
            var line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + text;
            try
            {
                lock (_lock)
                {
                    var fi = new FileInfo(Path);
                    if (fi.Exists && fi.Length > MaxBytes)
                    {
                        var old = Path + ".old";
                        try { File.Delete(old); } catch { }   // shortcut: giữ 1 bản cũ, đủ cho log chẩn đoán
                        File.Move(Path, old);
                    }
                    File.AppendAllText(Path, line + Environment.NewLine, _utf8);
                }
            }
            catch { }
            var h = Line;
            if (h != null) { try { h(line); } catch { } }
        }
    }
}
