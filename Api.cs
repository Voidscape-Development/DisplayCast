using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;

namespace DisplayCast;

/// <summary>Presets and the custom layouts they may use, as exported and imported.</summary>
record Bundle(Dictionary<string, Dictionary<string, ScreenState>>? Presets, Dictionary<string, float[][]>? Layouts);

/// <summary>HTTP control API and embedded web UI. Every mutating call returns the full state snapshot.</summary>
static class Api
{
    static readonly JsonSerializerOptions Compact = new(JsonSerializerDefaults.Web);
    static WebApplication? web;
    static TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Wakes the event streams so they send the new state now rather than at their next 1 s check.</summary>
    public static void Notify() => Interlocked.Exchange(ref changed, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    public static void Start()
    {
        var app = WebApplication.CreateSlimBuilder().Build();
        web = app;
        app.Urls.Add($"http://*:{App.Config.Port}");

        app.Use(async (ctx, next) =>
        {
            var password = App.Config.Password;
            if (string.IsNullOrEmpty(password) || Authorized(ctx.Request.Headers.Authorization, password)) { await next(); return; }
            ctx.Response.Headers.WWWAuthenticate = "Basic realm=\"DisplayCast\"";
            ctx.Response.StatusCode = 401;
        });

        app.MapGet("/", () => Results.Stream(Assembly.GetExecutingAssembly().GetManifestResourceStream("index.html")!, "text/html"));
        app.MapGet("/favicon.ico", () => Results.Stream(Assembly.GetExecutingAssembly().GetManifestResourceStream("icon.ico")!, "image/x-icon"));
        app.MapGet("/api/state", () => Do(() => { }));

        // Server-sent events: the full state whenever it changes (checked at least every second, so signal and source changes show too).
        app.MapGet("/api/events", async (HttpContext ctx) =>
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, app.Lifetime.ApplicationStopping);
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            string? last = null;
            while (!stop.IsCancellationRequested)
            {
                var wake = changed.Task;
                var json = JsonSerializer.Serialize(App.Invoke(Snapshot), Compact);
                if (json != last) { await ctx.Response.WriteAsync($"data: {last = json}\n\n"); await ctx.Response.Body.FlushAsync(); }
                await Task.WhenAny(wake, Task.Delay(1000, stop.Token));
            }
        });

        app.MapGet("/api/thumbnail", async (string source, HttpContext ctx) =>
        {
            if (await Thumbnails.Get(source) is not { } jpeg) return Results.NotFound();
            ctx.Response.Headers.CacheControl = "max-age=15";
            return Results.Bytes(jpeg, "image/jpeg");
        });

        app.MapPut("/api/screens/{id}", (string id, JsonObject patch) => OnScreen(id, st =>
        {
            var node = JsonSerializer.SerializeToNode(st, Config.Json)!.AsObject();
            foreach (var (name, value) in patch) node[name] = value?.DeepClone();
            return node.Deserialize<ScreenState>(Config.Json)!;
        }));
        foreach (var (action, visible) in new[] { ("show", true), ("hide", false) })
        {
            app.MapPost($"/api/screens/{{id}}/{action}", (string id) => OnScreen(id, st => st with { Visible = visible }));
            app.MapPost($"/api/{action}", () => Do(() => App.SetAll(visible)));
        }
        app.MapPost("/api/identify", () => Do(App.Identify));
        app.MapPost("/api/restart", () => Do(App.RestartPc));

        app.MapPut("/api/settings", (JsonObject s) =>
        {
            if (s["port"] is { } p && p.GetValue<int>() is < 1 or > 65535) return Results.BadRequest("Invalid port");
            return Do(() =>
            {
                var c = App.Config;
                var port = c.Port;
                if (s["runAtStartup"] is { } v) App.RunAtStartup = v.GetValue<bool>();
                if (s.ContainsKey("name")) c.Name = Text(s["name"]);
                if (s.ContainsKey("password")) c.Password = Text(s["password"]);
                if (s["discovery"] is { } d) c.Discovery = d.GetValue<bool>();
                if (s["port"] is { } n) c.Port = n.GetValue<int>();
                c.Save();
                if (c.Port != port) Restart(port);
            });
        });

        app.MapPut("/api/schedule", (List<ScheduleEntry> schedule) => Do(() => { App.Config.Schedule = schedule; App.Config.Save(); }));

        app.MapPut("/api/layouts/{name}", (string name, List<float[]> rects) => // not float[][]: that crashes the route analyzer
            Valid(name, [.. rects]) ? Do(() => SetLayouts(l => l[name] = [.. rects])) : Results.BadRequest($"A layout is 1–{Layouts.MaxSlots} [x, y, w, h] rects within 0–1, not named like a built-in one"));
        app.MapDelete("/api/layouts/{name}", (string name) => Do(() => SetLayouts(l => l.Remove(name))));

        app.MapGet("/api/presets", () => Results.Json(new Bundle(App.Config.Presets, App.Config.Layouts), Config.Json));
        app.MapPost("/api/presets", (Bundle b) => Do(() =>
        {
            foreach (var (name, preset) in b.Presets ?? []) App.Config.Presets[name] = preset;
            SetLayouts(l => { foreach (var (name, rects) in b.Layouts ?? []) if (Valid(name, rects)) l[name] = rects; });
        }));
        app.MapPost("/api/presets/{name}", (string name) => Do(() => { App.Config.Presets[name] = new(App.Config.Screens); App.Config.Save(); }));
        app.MapPost("/api/presets/{name}/apply", (string name) =>
            App.Config.Presets.TryGetValue(name, out var preset) ? Do(() => App.ApplyPreset(preset)) : Results.NotFound());
        app.MapDelete("/api/presets/{name}", (string name) => Do(() => { App.Config.Presets.Remove(name); App.Config.Save(); }));

        app.Start();
    }

    /// <summary>Moves the web server to the new port once this response is sent; goes back to the old one if the new one can't be bound.</summary>
    static void Restart(int old) => Task.Run(async () =>
    {
        await Task.Delay(500);
        await web!.StopAsync();
        await web.DisposeAsync();
        try { Start(); }
        catch (IOException)
        {
            App.Invoke(() => { App.Config.Port = old; App.Config.Save(); return 0; });
            Start();
        }
    });

    static string? Text(JsonNode? n) => n?.GetValue<string>().Trim() is { Length: > 0 } s ? s : null;

    static bool Valid(string name, float[][] rects) => !Layouts.BuiltIn.ContainsKey(name) && rects.Length is > 0 and <= Layouts.MaxSlots &&
        rects.All(r => r is [>= 0 and < 1, >= 0 and < 1, > 0 and <= 1, > 0 and <= 1] && r[0] + r[2] <= 1.001f && r[1] + r[3] <= 1.001f);

    /// <summary>Replaces the custom layouts with a changed copy; displays on a removed layout fall back to full.</summary>
    static void SetLayouts(Action<Dictionary<string, float[][]>> change)
    {
        var layouts = new Dictionary<string, float[][]>(App.Config.Layouts);
        change(layouts);
        App.Config.Layouts = layouts;
        App.Apply();
    }

    static bool Authorized(string? header, string password)
    {
        try { return header?.StartsWith("Basic ") == true && Encoding.UTF8.GetString(Convert.FromBase64String(header[6..])).Split(':', 2)[^1] == password; }
        catch (FormatException) { return false; }
    }

    static IResult OnScreen(string id, Func<ScreenState, ScreenState> change)
    {
        if (Screen.AllScreens.All(s => App.Id(s) != id)) return Results.NotFound();
        ScreenState next;
        try { next = change(App.State(id)); } catch (JsonException e) { return Results.BadRequest(e.Message); }
        if (Layouts.Find(next.Layout) == null) return Results.BadRequest("Unknown layout");
        return Do(() => { App.Config.Screens[id] = next; App.Apply(); });
    }

    /// <summary>Runs a change on the UI thread and returns the resulting state.</summary>
    static IResult Do(Action change) => Results.Json(App.Invoke(() => { change(); Notify(); return Snapshot(); }));

    static object Snapshot() => new
    {
        screens = Screen.AllScreens.Select(s => new { id = App.Id(s), s.Bounds.Width, s.Bounds.Height, s.Primary, state = App.State(App.Id(s)), signal = App.Signal(App.Id(s)) }).ToList(),
        sources = Sources.List().ToList(),
        audioDevices = AudioOut.Devices(),
        layouts = Layouts.All,
        presets = App.Config.Presets.Keys.ToList(),
        schedule = App.Config.Schedule,
        runAtStartup = App.RunAtStartup,
        name = Discovery.Name,
        settings = new { name = App.Config.Name, App.Config.Port, App.Config.Discovery, password = !string.IsNullOrEmpty(App.Config.Password) },
        peers = Discovery.Peers(),
    };
}
