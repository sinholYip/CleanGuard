using System;
using System.Windows;
using System.Windows.Interop;
using CleanGuard.Core;

namespace CleanGuard.Services
{
    public class GlobalHotkeyService : IDisposable
    {
        private const int HOTKEY_ID_PICKER = 9101;
        private const int HOTKEY_ID_MAIN = 9102;

        // VK_B = 0x42, VK_M = 0x4D
        private const uint VK_B = 0x42;
        private const uint VK_M = 0x4D;

        private IntPtr _hwnd;
        private HwndSource _source;

        public event Action OnTriggerPopupPicker;
        public event Action OnToggleMainWindow;

        public bool PickerHotkeyRegistered { get; private set; }
        public bool MainHotkeyRegistered { get; private set; }

        public void Attach(Window window)
        {
            WindowInteropHelper helper = new WindowInteropHelper(window);
            _hwnd = helper.EnsureHandle();
            _source = HwndSource.FromHwnd(_hwnd);
            if (_source != null)
            {
                _source.AddHook(WndProc);
            }

            // Ctrl + Alt + B : 十字准星截图拦截弹窗
            PickerHotkeyRegistered = NativeMethods.RegisterHotKey(
                _hwnd, HOTKEY_ID_PICKER,
                NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT, VK_B);

            // Ctrl + Alt + M : 呼出/隐藏主界面
            MainHotkeyRegistered = NativeMethods.RegisterHotKey(
                _hwnd, HOTKEY_ID_MAIN,
                NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT, VK_M);
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == NativeMethods.WM_HOTKEY)
            {
                int id = wParam.ToInt32();
                if (id == HOTKEY_ID_PICKER)
                {
                    handled = true;
                    if (OnTriggerPopupPicker != null) OnTriggerPopupPicker();
                }
                else if (id == HOTKEY_ID_MAIN)
                {
                    handled = true;
                    if (OnToggleMainWindow != null) OnToggleMainWindow();
                }
            }
            return IntPtr.Zero;
        }

        public void Dispose()
        {
            if (_hwnd != IntPtr.Zero)
            {
                if (PickerHotkeyRegistered) NativeMethods.UnregisterHotKey(_hwnd, HOTKEY_ID_PICKER);
                if (MainHotkeyRegistered) NativeMethods.UnregisterHotKey(_hwnd, HOTKEY_ID_MAIN);
                _hwnd = IntPtr.Zero;
            }
            if (_source != null)
            {
                _source.RemoveHook(WndProc);
                _source = null;
            }
        }
    }
}
