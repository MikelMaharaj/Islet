using System.Windows;
using Forms = System.Windows.Forms;

namespace Islet;

public partial class App : Application
{
    Mutex? _single;
    Forms.NotifyIcon? _tray;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--fps", var pipe]) { Shutdown(FpsHelper.Run(pipe)); return; }
        if (e.Args is ["--restore-taskbar"]) { Desk.RestoreTaskbars(); Shutdown(); return; }
        // Whatever ends this process, Windows' own taskbar must come back.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { if (Store.Data.Settings.TaskbarReplaces) Desk.RestoreTaskbars(); };
        AppDomain.CurrentDomain.UnhandledException += (_, _) => Desk.RestoreTaskbars();
        Motion.Attach();
        if (e.Args is ["--test", var dir]) { SelfTest.Run(dir); return; }

        // Drawn by the processor: a small, mostly still window doesn't need the graphics card.
        if (Environment.GetEnvironmentVariable("ISLET_GPU") == null) System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
        _single = new Mutex(true, "Islet.SingleInstance." + Store.Dir.Replace('\\', '/'), out var first);
        if (!first) { Shutdown(); return; }
        DispatcherUnhandledException += (_, a) => { Store.Log(a.Exception); a.Handled = true; };

        Store.Load();
        var w = new MainWindow();
        w.Show();
        if (Islet.MainWindow.Bench is { } b) SelfTest.Bench(w, b);

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => w.OpenByKeyboard());
        menu.Items.Add("Move to next monitor", null, (_, _) => w.NextMonitor());
        menu.Items.Add("Settings", null, (_, _) => w.OpenByKeyboard("Settings"));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit Islet", null, (_, _) => w.Quit());
        _tray = new Forms.NotifyIcon { Text = "Islet", Visible = true, ContextMenuStrip = menu, Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) };
        _tray.MouseClick += (_, a) => { if (a.Button == Forms.MouseButtons.Left) w.OpenByKeyboard(); };
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        base.OnExit(e);
    }
}
