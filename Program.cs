using System.Diagnostics;
using Microsoft.Win32;

namespace DisplayCast;

static class Program
{
    [STAThread]
    static void Main()
    {
        using var single = new Mutex(true, "DisplayCast", out var first);
        if (!first) return;
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        try { Sources.Init(); App.Start(); }
        catch (Exception e) { MessageBox.Show(e.Message, "DisplayCast", MessageBoxButtons.OK, MessageBoxIcon.Error); return; }
        Application.Run();
    }
}

/// <summary>Owns the config and the per-display windows. All members run on the UI thread; other threads go through <see cref="Invoke"/>.</summary>
static class App
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public static readonly Config Config = Config.Load();
    static readonly Dictionary<string, ScreenWindow> windows = [];
    static readonly Control ui = new();
    static readonly System.Windows.Forms.Timer clock = new() { Interval = 5000 };
    static readonly NotifyIcon tray = new() { Icon = new(typeof(App).Assembly.GetManifestResourceStream("icon.ico")!, SystemInformation.SmallIconSize), Text = "DisplayCast" };

    public static bool RunAtStartup
    {
        get => Registry.CurrentUser.OpenSubKey(RunKey)?.GetValue("DisplayCast") != null;
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue("DisplayCast", $"\"{Environment.ProcessPath}\""); else key.DeleteValue("DisplayCast", false);
        }
    }

    public static void Start()
    {
        _ = ui.Handle; // create the handle so other threads can Invoke
        foreach (var id in Screen.AllScreens.Select(Id)) Config.Screens[id] = State(id) with { Visible = State(id).ShowOnStartup };
        Apply();
        SystemEvents.DisplaySettingsChanged += (_, _) => ui.BeginInvoke(Apply);
        Api.Start();
        Discovery.Start();

        var menu = new ContextMenuStrip { ImageScalingSize = SystemInformation.SmallIconSize }; // DPI-sized margin, so the check fits whole and doesn't overlap the text
        menu.Items.Add("Open web interface", null, (_, _) => Process.Start(new ProcessStartInfo($"http://localhost:{Config.Port}") { UseShellExecute = true }));
        menu.Items.Add("Identify displays", null, (_, _) => Identify());
        menu.Items.Add("Show all", null, (_, _) => SetAll(true));
        menu.Items.Add("Hide all", null, (_, _) => SetAll(false));
        var auto = new ToolStripMenuItem("Run at Windows startup", null, (_, _) => RunAtStartup = !RunAtStartup);
        menu.Items.Add(auto);
        menu.Items.Add("Exit", null, (_, _) => { tray.Visible = false; Process.GetCurrentProcess().Kill(); }); // Environment.Exit hangs: the web host's ProcessExit handler waits for a dispose that never comes
        menu.Opening += (_, _) => auto.Checked = RunAtStartup;
        tray.ContextMenuStrip = menu;
        tray.Visible = true;

        var last = DateTime.Now.ToString("HH:mm");
        clock.Tick += (_, _) =>
        {
            var now = DateTime.Now;
            if (now.ToString("HH:mm") == last) return;
            last = now.ToString("HH:mm");
            foreach (var e in Config.Schedule.Where(e => e.Time == last && (e.Days is not { Length: > 0 } d || d.Contains((int)now.DayOfWeek))))
                if (Config.Presets.TryGetValue(e.Preset, out var preset)) ApplyPreset(preset);
        };
        clock.Start();
    }

    public static T Invoke<T>(Func<T> f) => ui.Invoke(f);
    public static string Id(Screen s) => s.DeviceName.TrimStart('\\', '.');
    /// <summary>A display's state; a layout that no longer exists (deleted, or from an imported preset) reads as full.</summary>
    public static ScreenState State(string id) => Config.Screens.GetValueOrDefault(id) is { } st ? Layouts.Find(st.Layout) == null ? st with { Layout = "full" } : st : new();
    public static object?[]? Signal(string id) => windows.GetValueOrDefault(id)?.Status();

    /// <summary>Shows each display's id, resolution and role full-size on it for 5 s.</summary>
    public static void Identify()
    {
        foreach (var s in Screen.AllScreens)
            if (windows.TryGetValue(Id(s), out var w)) w.Identify(s, $"{Id(s)}\n{s.Bounds.Width}×{s.Bounds.Height}{(s.Primary ? "\nPrimary" : "")}");
        Task.Delay(5100).ContinueWith(_ => ui.BeginInvoke(Apply)); // hide the windows that were hidden
    }

    /// <summary>Force-restarts the PC: open applications are closed without saving.</summary>
    public static void RestartPc() => Process.Start(new ProcessStartInfo("shutdown", "/r /f /t 0") { CreateNoWindow = true });

    public static void SetAll(bool visible)
    {
        foreach (var id in Screen.AllScreens.Select(Id)) Config.Screens[id] = State(id) with { Visible = visible };
        Apply();
    }

    public static void ApplyPreset(Dictionary<string, ScreenState> preset)
    {
        foreach (var (id, st) in preset) Config.Screens[id] = st with { ShowOnStartup = State(id).ShowOnStartup };
        Apply();
    }

    /// <summary>Pushes the config to the windows (creating them for new displays, hiding those of unplugged ones) and saves it.</summary>
    public static void Apply()
    {
        foreach (var s in Screen.AllScreens)
        {
            if (!windows.TryGetValue(Id(s), out var w)) windows[Id(s)] = w = new ScreenWindow();
            w.Apply(s, State(Id(s)));
        }
        foreach (var id in windows.Keys.Except(Screen.AllScreens.Select(Id))) windows[id].Apply(Screen.PrimaryScreen!, new());
        Config.Save();
        Api.Notify();
    }
}
