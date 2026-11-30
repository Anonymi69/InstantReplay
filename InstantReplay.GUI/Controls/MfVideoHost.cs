using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace InstantReplay.GUI.Controls;

/// <summary>
/// Native child window used as the Media Foundation Enhanced Video Renderer target.
/// </summary>
public sealed class MfVideoHost : HwndHost
{
    private const string WindowClassName = "InstantReplayMfVideoHost";
    private const int WmEraseBackground = 0x0082;
    private const uint WsChild = 0x40000000;
    private const uint WsVisible = 0x10000000;
    private const uint WsClipChildren = 0x02000000;
    private const uint WsClipSiblings = 0x04000000;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;

    private const int ErrorClassAlreadyExists = 1410;
    private static bool _classRegistered;
    private static readonly object ClassLock = new();
    private IntPtr _hwnd;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint Size;
        public uint Style;
        public IntPtr WindowProc;
        public int ClassExtra;
        public int WindowExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr Background;
        public string? MenuName;
        public string ClassName;
        public IntPtr SmallIcon;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    private static readonly WndProcDelegate StaticWndProc = OnStaticWndProc;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WndClassEx wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

    public IntPtr VideoHandle => _hwnd;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        EnsureWindowClass();

        _hwnd = CreateWindowEx(0, WindowClassName, string.Empty,
            WsChild | WsVisible | WsClipChildren | WsClipSiblings,
            0, 0, 16, 16, hwndParent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            int error = Marshal.GetLastWin32Error();
            throw new InvalidOperationException($"Could not create the Media Foundation video surface (Win32 error {error}).");
        }

        return new HandleRef(this, _hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd)
    {
        _hwnd = IntPtr.Zero;
        DestroyWindow(hwnd.Handle);
    }

    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmEraseBackground)
        {
            handled = true;
            return new IntPtr(1);
        }
        return IntPtr.Zero;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (_hwnd == IntPtr.Zero) return;

        double scale = 1;
        try
        {
            PresentationSource? source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget != null) scale = source.CompositionTarget.TransformToDevice.M11;
        }
        catch { }

        int width = Math.Max(1, (int)Math.Round(sizeInfo.NewSize.Width * scale));
        int height = Math.Max(1, (int)Math.Round(sizeInfo.NewSize.Height * scale));
        SetWindowPos(_hwnd, IntPtr.Zero, 0, 0, width, height, SwpNoZOrder | SwpNoActivate);
    }

    private static IntPtr OnStaticWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmEraseBackground) return new IntPtr(1);
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private static void EnsureWindowClass()
    {
        lock (ClassLock)
        {
            if (_classRegistered) return;

            var wc = new WndClassEx
            {
                Size = (uint)Marshal.SizeOf(typeof(WndClassEx)),
                Style = 0,
                WindowProc = Marshal.GetFunctionPointerForDelegate(StaticWndProc),
                ClassExtra = 0,
                WindowExtra = 0,
                Instance = Marshal.GetHINSTANCE(typeof(MfVideoHost).Module),
                Icon = IntPtr.Zero,
                Cursor = IntPtr.Zero,
                Background = IntPtr.Zero,
                MenuName = null,
                ClassName = WindowClassName,
                SmallIcon = IntPtr.Zero
            };

            ushort atom = RegisterClassEx(ref wc);
            int error = Marshal.GetLastWin32Error();
            if (atom == 0 && error != ErrorClassAlreadyExists)
                throw new InvalidOperationException($"Could not register the Media Foundation video window class (Win32 error {error}).");

            _classRegistered = true;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
}
