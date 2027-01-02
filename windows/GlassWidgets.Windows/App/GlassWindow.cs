using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace GlassWidgets.Windows;

/// <summary>
/// One widget on the desktop: a borderless window under all normal windows, hidden from Alt+Tab and the taskbar,
/// and draggable. Position and size are in WPF's units (1/96 inch), including the soft edge.
/// </summary>
internal sealed class GlassWindow : Window
{
    private readonly GlassPanel _glass;
    public Feature Feature { get; }
    public bool Simple { get; }
    public IntPtr Handle { get; private set; }
    public UIElement? Glance => _glass.Holder.Child;

    /// <summary>The widget itself, without the soft edge.</summary>
    public Box Frame => new(Left + GlassPanel.Edge, Top + GlassPanel.Edge, Width - GlassPanel.Edge * 2, Height - GlassPanel.Edge * 2);
    public void MoveTo(double x, double y) { Left = x - GlassPanel.Edge; Top = y - GlassPanel.Edge; }

    public GlassWindow(Feature feature, bool simple, double tint)
    {
        Feature = feature;
        Simple = simple;
        Title = feature.Spec.Title;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        UseLayoutRounding = true;
        var columns = simple ? 1 : feature.Spec.Columns;
        _glass = new GlassPanel(columns * DesktopGrid.Step - DesktopGrid.Gap, DesktopGrid.Unit, simple, tint);
        Width = _glass.Width;
        Height = _glass.Height;
        _glass.Holder.Child = simple ? feature.Simple(false) : feature.Detailed(false);
        Content = _glass;
        SourceInitialized += (_, _) => PinToDesktop();
        MouseLeftButtonDown += OnPress;
        PreviewMouseDown += (_, e) => { WidgetManager.Current?.ClosePeek(unlessOf: this); if (FindField(e.OriginalSource) != null) AllowTyping(true); };
        Deactivated += (_, _) => AllowTyping(false);
        ContextMenu = new ContextMenu();
        ContextMenuOpening += (_, _) => WidgetManager.Current?.FillMenu(this);
    }

    public void SetTint(double tint) => _glass.SetTint(tint);

    private static TextBox? FindField(object source)
    {
        for (var d = source as DependencyObject; d is Visual; d = VisualTreeHelper.GetParent(d)) if (d is TextBox t) return t;
        return null;
    }

    private void OnPress(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled) return;
        var m = WidgetManager.Current;
        var (left, top) = (Left, Top);
        if (m is { Settings.Locked: false })
        {
            try { DragMove(); } catch (InvalidOperationException) { }
        }
        if (Math.Abs(Left - left) > 2 || Math.Abs(Top - top) > 2) m?.Settle(this);
        else { (Left, Top) = (left, top); if (Simple) m?.TogglePeek(this); }
    }

    // ---- Under everything else

    /// <summary>
    /// While the desktop itself is in front (Win+D), widgets have to sit on top of it or they'd vanish behind it.
    /// Set again and again, and only acts when something has to change.
    /// </summary>
    public bool OverDesktop
    {
        get => _overDesktop;
        set
        {
            if (Handle == IntPtr.Zero || (_overDesktop == value && IsOnTop == value)) return;
            _overDesktop = value;
            void Put(IntPtr where) => Native.SetWindowPos(Handle, where, 0, 0, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOMOVE | Native.SWP_NOACTIVATE);
            if (value)
            {
                Put(Native.HWND_TOPMOST);
                // After its menu was open, Windows can say yes and leave the widget where it is, however often it's asked.
                // Taking it off the top first, where it isn't, gets it there.
                if (!IsOnTop) { Put(Native.HWND_NOTOPMOST); Put(Native.HWND_TOPMOST); }
            }
            else { Put(Native.HWND_NOTOPMOST); Put(Native.HWND_BOTTOM); }
        }
    }
    private bool IsOnTop => (Native.GetWindowLongPtr(Handle, Native.GWL_EXSTYLE).ToInt64() & Native.WS_EX_TOPMOST) != 0;
    private bool _overDesktop;

    private void PinToDesktop()
    {
        Handle = new WindowInteropHelper(this).Handle;
        AllowTyping(false);
        HwndSource.FromHwnd(Handle)?.AddHook(OnMessage);
        Native.SetWindowPos(Handle, Native.HWND_BOTTOM, 0, 0, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOMOVE | Native.SWP_NOACTIVATE);
    }

    /// <summary>Widgets never take the keyboard, except while someone types in one of their fields.</summary>
    public void AllowTyping(bool on)
    {
        if (Handle == IntPtr.Zero) return;
        var ex = Native.GetWindowLongPtr(Handle, Native.GWL_EXSTYLE).ToInt64() | Native.WS_EX_TOOLWINDOW;
        ex = on ? ex & ~(long)Native.WS_EX_NOACTIVATE : ex | Native.WS_EX_NOACTIVATE;
        Native.SetWindowLongPtr(Handle, Native.GWL_EXSTYLE, new IntPtr(ex));
        if (on) Activate();
    }

    private IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Alt+F4 while typing in a widget: it's part of the desktop, not a window to close.
        if (msg == Native.WM_SYSCOMMAND && ((int)wParam & 0xFFF0) == Native.SC_CLOSE) handled = true;
        // Windows doesn't show a window that never takes the keyboard moving until it's let go, so move it along here.
        if (msg == Native.WM_MOVING && SystemParameters.DragFullWindows)
        {
            var at = System.Runtime.InteropServices.Marshal.PtrToStructure<Native.POINT>(lParam);       // the top left corner starts the rectangle
            Native.SetWindowPos(hwnd, IntPtr.Zero, at.X, at.Y, 0, 0, Native.SWP_NOSIZE | Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        }
        // Whenever Windows tries to raise the widget, send it back to the bottom of the stack.
        if (msg == Native.WM_WINDOWPOSCHANGING && !_overDesktop)
        {
            var pos = System.Runtime.InteropServices.Marshal.PtrToStructure<Native.WINDOWPOS>(lParam);
            if (pos.hwndInsertAfter != Native.HWND_NOTOPMOST)
            {
                pos.hwndInsertAfter = Native.HWND_BOTTOM;
                pos.flags &= ~Native.SWP_NOZORDER;
                System.Runtime.InteropServices.Marshal.StructureToPtr(pos, lParam, false);
            }
        }
        return IntPtr.Zero;
    }
}
