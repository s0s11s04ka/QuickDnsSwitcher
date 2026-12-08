using System;
using System.Runtime.InteropServices;

namespace QuickDnsSwitcher.Helpers
{
    public static class SingleInstanceHelper
    {
        private const uint MsgFltAllow = 1;
        private static readonly IntPtr HwndBroadcast = new IntPtr(0xFFFF);

        public static readonly uint ShowWindowMessage =
            RegisterWindowMessage("QuickDnsSwitcher_ShowExistingInstance_v1");

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint RegisterWindowMessage(string lpString);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ChangeWindowMessageFilterEx(
            IntPtr hWnd,
            uint msg,
            uint action,
            IntPtr pChangeFilterStruct);

        public static void AllowShowWindowMessage(IntPtr hwnd)
        {
            if (hwnd != IntPtr.Zero && ShowWindowMessage != 0)
            {
                ChangeWindowMessageFilterEx(hwnd, ShowWindowMessage, MsgFltAllow, IntPtr.Zero);
            }
        }

        public static void NotifyExistingInstance()
        {
            if (ShowWindowMessage != 0)
            {
                PostMessage(HwndBroadcast, ShowWindowMessage, IntPtr.Zero, IntPtr.Zero);
            }
        }
    }
}
