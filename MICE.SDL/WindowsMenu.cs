using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MICE.SDL
{
    /// <summary>
    /// A native Win32 menu bar on the SDL window (SDL has no menus of its own). Menu clicks arrive as WM_COMMAND, which
    /// Windows sends straight to the window procedure (SDL's message hook only sees posted messages), so the window
    /// procedure is subclassed to pick them up. Windows only; elsewhere the keyboard shortcuts do the same things.
    /// </summary>
    public sealed unsafe class WindowsMenu
    {
        private const uint WM_COMMAND = 0x0111;
        private const int GWLP_WNDPROC = -4;
        private const uint MF_STRING = 0x0000;
        private const uint MF_POPUP = 0x0010;
        private const uint MF_SEPARATOR = 0x0800;
        private const uint MF_CHECKED = 0x0008;
        private const uint MF_UNCHECKED = 0x0000;
        private const uint MF_BYCOMMAND = 0x0000;

        private static readonly ConcurrentQueue<MenuCommand> Commands = new ConcurrentQueue<MenuCommand>();
        private static IntPtr originalWindowProcedure;

        private readonly IntPtr hwnd;
        private readonly IntPtr menuBar;

        public WindowsMenu(IntPtr hwnd)
        {
            this.hwnd = hwnd;
            this.menuBar = CreateMenu();

            var file = CreatePopupMenu();
            AppendMenuW(file, MF_STRING, (UIntPtr)MenuCommand.Open, "&Open...\tCtrl+O");
            AppendMenuW(file, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW(file, MF_STRING, (UIntPtr)MenuCommand.Exit, "E&xit\tAlt+F4");
            AppendMenuW(this.menuBar, MF_POPUP, (UIntPtr)(ulong)file, "&File");

            var game = CreatePopupMenu();
            AppendMenuW(game, MF_STRING, (UIntPtr)MenuCommand.Pause, "&Pause\tEsc");
            AppendMenuW(game, MF_STRING, (UIntPtr)MenuCommand.SoftReset, "&Soft Reset\tCtrl+R");
            AppendMenuW(game, MF_STRING, (UIntPtr)MenuCommand.HardReset, "&Hard Reset\tCtrl+T");
            AppendMenuW(game, MF_STRING, (UIntPtr)MenuCommand.PowerOff, "Power &Off");
            AppendMenuW(this.menuBar, MF_POPUP, (UIntPtr)(ulong)game, "&Game");

            var view = CreatePopupMenu();
            AppendMenuW(view, MF_STRING, (UIntPtr)MenuCommand.Scale1, "&1x\tCtrl+1");
            AppendMenuW(view, MF_STRING, (UIntPtr)MenuCommand.Scale2, "&2x\tCtrl+2");
            AppendMenuW(view, MF_STRING, (UIntPtr)MenuCommand.Scale3, "&3x\tCtrl+3");
            AppendMenuW(view, MF_STRING, (UIntPtr)MenuCommand.Scale4, "&4x\tCtrl+4");
            AppendMenuW(view, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW(view, MF_STRING, (UIntPtr)MenuCommand.IntegerScaling, "&Integer Scaling\tCtrl+I");
            AppendMenuW(view, MF_STRING, (UIntPtr)MenuCommand.Fullscreen, "&Fullscreen\tF11");
            AppendMenuW(this.menuBar, MF_POPUP, (UIntPtr)(ulong)view, "&View");

            var audio = CreatePopupMenu();
            AppendMenuW(audio, MF_STRING, (UIntPtr)MenuCommand.Mute, "&Mute\tCtrl+M");
            AppendMenuW(this.menuBar, MF_POPUP, (UIntPtr)(ulong)audio, "&Audio");

            SetMenu(hwnd, this.menuBar);

            delegate* unmanaged[Stdcall]<IntPtr, uint, UIntPtr, IntPtr, IntPtr> procedure = &WindowProcedure;
            originalWindowProcedure = SetWindowLongPtrW(hwnd, GWLP_WNDPROC, (IntPtr)procedure);
        }

        /// <summary>
        /// Takes the next menu command that was clicked, if any.
        /// </summary>
        public static bool TryTakeCommand(out MenuCommand command) => Commands.TryDequeue(out command);

        /// <summary>
        /// Shows or hides the menu bar (hidden in fullscreen).
        /// </summary>
        public void SetVisible(bool isVisible) => SetMenu(this.hwnd, isVisible ? this.menuBar : IntPtr.Zero);

        public void SetChecked(MenuCommand command, bool isChecked)
            => CheckMenuItem(this.menuBar, (uint)command, MF_BYCOMMAND | (isChecked ? MF_CHECKED : MF_UNCHECKED));

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvStdcall) })]
        private static IntPtr WindowProcedure(IntPtr hwnd, uint message, UIntPtr wParam, IntPtr lParam)
        {
            // A menu click: the high word of wParam is 0 and lParam is 0 (controls and accelerators set them).
            if (message == WM_COMMAND && lParam == IntPtr.Zero && ((ulong)wParam >> 16) == 0)
            {
                Commands.Enqueue((MenuCommand)((ulong)wParam & 0xFFFF));
                return IntPtr.Zero;
            }

            return CallWindowProcW(originalWindowProcedure, hwnd, message, wParam, lParam);
        }

        [DllImport("user32.dll")]
        private static extern IntPtr CreateMenu();

        [DllImport("user32.dll")]
        private static extern IntPtr CreatePopupMenu();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool AppendMenuW(IntPtr menu, uint flags, UIntPtr id, string? text);

        [DllImport("user32.dll")]
        private static extern bool SetMenu(IntPtr hwnd, IntPtr menu);

        [DllImport("user32.dll")]
        private static extern uint CheckMenuItem(IntPtr menu, uint id, uint check);

        [DllImport("user32.dll")]
        private static extern IntPtr SetWindowLongPtrW(IntPtr hwnd, int index, IntPtr value);

        [DllImport("user32.dll")]
        private static extern IntPtr CallWindowProcW(IntPtr previous, IntPtr hwnd, uint message, UIntPtr wParam, IntPtr lParam);
    }
}
