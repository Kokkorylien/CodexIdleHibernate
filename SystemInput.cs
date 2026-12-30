using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace CodexIdleHibernate
{
    // Read Windows' latest input timestamp at each decision, across all applications.
    // No input hooks, polling timer, key values, text, or mouse coordinates are needed.
    public static class SystemInput
    {
        [StructLayout(LayoutKind.Sequential)]
        struct LastInput { public uint size, tick; }
        [DllImport("user32.dll", SetLastError = true)] static extern bool GetLastInputInfo(ref LastInput input);
        public static bool IsRecent(uint lastInputTick, uint nowTick)
        {
            return unchecked(nowTick - lastInputTick) < 60000;
        }
        public static bool HasRecentInput()
        {
            var input = new LastInput { size = (uint)Marshal.SizeOf(typeof(LastInput)) };
            if (!GetLastInputInfo(ref input)) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取用户操作状态，监测已停止。");
            return IsRecent(input.tick, unchecked((uint)Environment.TickCount));
        }
    }
}
