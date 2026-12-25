using System;
using System.IO;

namespace LanGroupCall.Shared
{
    /// <summary>Thư mục dữ liệu người dùng (%APPDATA%\LanGroupCall) — ghi được cả khi exe nằm trong Program Files.</summary>
    public static class AppPaths
    {
        public static string DataDir
        {
            get
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LanGroupCall");
                Directory.CreateDirectory(dir);
                return dir;
            }
        }

        public static string File(string name) { return Path.Combine(DataDir, name); }
    }
}
