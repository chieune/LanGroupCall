using System.Runtime.InteropServices;

namespace LanGroupCall.Shared
{
    /// <summary>Giữ máy không sleep / không tắt màn hình (winmm/kernel32 — có từ Windows 2000).</summary>
    public static class Native
    {
        [DllImport("kernel32.dll")]
        public static extern uint SetThreadExecutionState(uint esFlags);

        public const uint ES_CONTINUOUS = 0x80000000;
        public const uint ES_SYSTEM_REQUIRED = 0x00000001;
        public const uint ES_DISPLAY_REQUIRED = 0x00000002;

        /// <summary>Gọi lúc mở app và nhắc lại mỗi 30 s (một số driver reset cờ này).</summary>
        public static void KeepAwake()
        {
            SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED);
        }

        /// <summary>Trả quyền cho hệ điều hành khi thoát.</summary>
        public static void AllowSleep()
        {
            SetThreadExecutionState(ES_CONTINUOUS);
        }
    }
}
