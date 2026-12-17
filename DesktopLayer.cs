namespace UnderTheSkin;

/// <summary>
/// The slot between the real wallpaper and the desktop icons. Nothing here touches the
/// system wallpaper setting, so it works when wallpaper personalization is locked by policy.
/// </summary>
internal sealed class DesktopLayer
{
    public enum LayoutKind
    {
        /// <summary>Windows 11 24H2+: Progman hosts SHELLDLL_DefView (icons) above a WorkerW (wallpaper).</summary>
        Modern,
        /// <summary>Older builds: icons live in a top-level WorkerW; the next WorkerW behind it is ours to use.</summary>
        Legacy,
    }

    private const uint SpawnWorkerMessage = 0x052C;

    public LayoutKind Layout { get; }
    public IntPtr Parent { get; }
    private readonly IntPtr _iconView;

    private DesktopLayer(LayoutKind layout, IntPtr parent, IntPtr iconView)
    {
        Layout = layout;
        Parent = parent;
        _iconView = iconView;
    }

    public bool IsAlive => Native.IsWindow(Parent) && (Layout == LayoutKind.Legacy || Native.IsWindow(_iconView));

    public string Description => Layout == LayoutKind.Modern ? "Windows 11 24H2+ desktop" : "classic desktop";

    public static DesktopLayer? Find()
    {
        var progman = Native.FindWindow("Progman", null);
        if (progman == IntPtr.Zero)
            return null;

        // Ask Explorer to split the wallpaper into its own WorkerW. The 0xD/1 arguments are what
        // 24H2 expects; older builds ignore them and treat it like the classic 0/0 form.
        Native.SendMessageTimeout(progman, SpawnWorkerMessage, 0xD, 1, Native.SMTO_NORMAL, 1000, out _);

        var legacy = FindLegacyWorker();
        if (legacy == IntPtr.Zero)
        {
            Native.SendMessageTimeout(progman, SpawnWorkerMessage, IntPtr.Zero, IntPtr.Zero, Native.SMTO_NORMAL, 1000, out _);
            legacy = FindLegacyWorker();
        }
        if (legacy != IntPtr.Zero)
            return new DesktopLayer(LayoutKind.Legacy, legacy, IntPtr.Zero);

        var iconView = Native.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        return iconView == IntPtr.Zero ? null : new DesktopLayer(LayoutKind.Modern, progman, iconView);
    }

    private static IntPtr FindLegacyWorker()
    {
        var found = IntPtr.Zero;
        Native.EnumWindows((top, _) =>
        {
            if (Native.ClassOf(top) == "WorkerW" && Native.FindWindowEx(top, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
            {
                found = Native.FindWindowEx(IntPtr.Zero, top, "WorkerW", null);
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>Re-parents a top-level window into the desktop and turns it into a plain child window.</summary>
    public void Adopt(IntPtr hwnd)
    {
        var style = (long)Native.GetWindowLongPtr(hwnd, Native.GWL_STYLE);
        style &= ~(Native.WS_POPUP | Native.WS_CAPTION | Native.WS_THICKFRAME);
        style |= Native.WS_CHILD | Native.WS_CLIPSIBLINGS | Native.WS_CLIPCHILDREN;
        Native.SetWindowLongPtr(hwnd, Native.GWL_STYLE, (IntPtr)style);

        var exStyle = (long)Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE);
        exStyle &= ~Native.WS_EX_APPWINDOW;
        exStyle |= Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
        Native.SetWindowLongPtr(hwnd, Native.GWL_EXSTYLE, (IntPtr)exStyle);

        // A null return is also the success value for a window that had no parent, so check the error code.
        if (Native.SetParent(hwnd, Parent) == IntPtr.Zero)
        {
            var error = System.Runtime.InteropServices.Marshal.GetLastPInvokeError();
            if (error != 0)
                throw new InvalidOperationException($"SetParent failed (Win32 error {error}).");
        }
    }

    /// <summary>Moves the window over the given monitor (screen coordinates) and just under the icons.</summary>
    public void Place(IntPtr hwnd, Rectangle screenBounds)
    {
        var rect = new Native.RECT(screenBounds);
        Native.MapWindowPoints(IntPtr.Zero, Parent, ref rect, 2);

        var flags = Native.SWP_NOACTIVATE | Native.SWP_FRAMECHANGED;
        if (Layout == LayoutKind.Legacy)
            flags |= Native.SWP_NOZORDER;

        Native.SetWindowPos(hwnd, _iconView, rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top, flags);
    }

    public bool Owns(IntPtr hwnd) => Native.IsWindow(hwnd) && Native.GetParent(hwnd) == Parent;

    /// <summary>On 24H2+ Explorer can restack its children; put ours back under the icons if that happened.</summary>
    public void EnsureBelowIcons(IntPtr hwnd)
    {
        if (Layout != LayoutKind.Modern)
            return;

        // Siblings are ordered top to bottom: anything between the icons and us is fine only if it's another
        // window of ours; if we hit the wallpaper WorkerW first, we've been pushed underneath it.
        for (var h = Native.GetWindow(_iconView, Native.GW_HWNDNEXT); h != IntPtr.Zero; h = Native.GetWindow(h, Native.GW_HWNDNEXT))
        {
            if (h == hwnd)
                return;
            if (Native.ClassOf(h) == "WorkerW")
                break;
        }
        Native.SetWindowPos(hwnd, _iconView, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
    }

    /// <summary>Forces Explorer to repaint so no stale frame lingers after our windows go away.</summary>
    public void Repaint() =>
        Native.RedrawWindow(Parent, IntPtr.Zero, IntPtr.Zero,
            Native.RDW_INVALIDATE | Native.RDW_ERASE | Native.RDW_ALLCHILDREN | Native.RDW_UPDATENOW);
}
