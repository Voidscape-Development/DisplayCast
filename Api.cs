using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;

namespace DisplayCast;

/// <summary>HTTP control API and embedded web UI. Every mutating call returns the full state snapshot.</summary>
static class Api
{
    public static void Start()
    {
        var app = WebApplication.CreateSlimBuilder().Build();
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

        app.MapPut("/api/settings", (JsonObject s) => Do(() => { if (s["runAtStartup"] is { } v) App.RunAtStartup = v.GetValue<bool>(); }));

        app.MapPost("/api/presets/{name}", (string name) => Do(() => { App.Config.Presets[name] = new(App.Config.Screens); App.Config.Save(); }));
        app.MapPost("/api/presets/{name}/apply", (string name) =>
            App.Config.Presets.TryGetValue(name, out var preset) ? Do(() => App.ApplyPreset(preset)) : Results.NotFound());
        app.MapDelete("/api/presets/{name}", (string name) => Do(() => { App.Config.Presets.Remove(name); App.Config.Save(); }));

        app.Start();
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
        if (!Layouts.All.ContainsKey(next.Layout)) return Results.BadRequest("Unknown layout");
        return Do(() => { App.Config.Screens[id] = next; App.Apply(); });
    }

    /// <summary>Runs a change on the UI thread and returns the resulting state.</summary>
    static IResult Do(Action change) => Results.Json(App.Invoke(() =>
    {
        change();
        return new
        {
            screens = Screen.AllScreens.Select(s => new { id = App.Id(s), s.Bounds.Width, s.Bounds.Height, s.Primary, state = App.State(App.Id(s)) }).ToList(),
            sources = Sources.List().ToList(),
            audioDevices = AudioOut.Devices(),
            layouts = Layouts.All.ToDictionary(l => l.Key, l => l.Value.Select(r => new[] { r.X, r.Y, r.Width, r.Height })),
            presets = App.Config.Presets.Keys.ToList(),
            runAtStartup = App.RunAtStartup,
            name = Discovery.Name,
            peers = Discovery.Peers(),
        };
    }));
}
