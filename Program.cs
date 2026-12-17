namespace UnderTheSkin;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is [DepthCutter.Switch, _, _, _])
            return DepthCutter.Run(args);

        using var instance = new Mutex(true, @"Local\UnderTheSkin.SingleInstance", out var isFirst);
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\UnderTheSkin.Show");
        if (!isFirst)
        {
            showSignal.Set();
            return 0;
        }

        ApplicationConfiguration.Initialize();
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        Application.ThreadException += (_, e) => Log.Write($"Unhandled UI exception: {e.Exception}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write($"Fatal: {e.ExceptionObject}");

        Log.Write("Started.");
        Application.Run(new AppController(showSignal));
        return 0;
    }
}

internal static class AppIcon
{
    private static Icon? _icon;

    /// <summary>Drawn at runtime so the project ships without binary assets.</summary>
    public static Icon Create()
    {
        if (_icon is not null)
            return _icon;

        using var bitmap = new Bitmap(64, 64);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var back = new System.Drawing.Drawing2D.LinearGradientBrush(
                new Rectangle(0, 0, 64, 64), Color.FromArgb(0x3B, 0x82, 0xF6), Color.FromArgb(0x8B, 0x5C, 0xF6), 45f);
            using var frame = RoundedRect(new Rectangle(2, 6, 60, 52), 10);
            g.FillPath(back, frame);

            // Stacked layers: the wallpaper slips between the desktop and the icons.
            using var layer = new SolidBrush(Color.FromArgb(230, Color.White));
            using var faint = new SolidBrush(Color.FromArgb(120, Color.White));
            g.FillRectangle(faint, 14, 18, 36, 8);
            g.FillRectangle(layer, 14, 30, 36, 8);
            g.FillRectangle(faint, 14, 42, 36, 6);
        }
        _icon = Icon.FromHandle(bitmap.GetHicon());
        return _icon;
    }

    private static System.Drawing.Drawing2D.GraphicsPath RoundedRect(Rectangle r, int radius)
    {
        var path = new System.Drawing.Drawing2D.GraphicsPath();
        var d = radius * 2;
        path.AddArc(r.Left, r.Top, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
