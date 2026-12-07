using System.Text.Json;

namespace DisplayCast;

/// <summary>Everything one display shows. Sources are "ndi:NAME" / "omt:NAME", indexed by layout slot.</summary>
public record ScreenState
{
    public string Layout { get; init; } = "full";
    public string?[] Sources { get; init; } = [];
    public bool Visible { get; init; }
    public bool ShowOnStartup { get; init; }
    public bool Labels { get; init; }
    public int AudioSlot { get; init; }
    public string? AudioDevice { get; init; }
    public float Volume { get; init; } = 1;
    public bool Muted { get; init; } = true;
    /// <summary>Per slot: crop to fill the cell instead of letterboxing.</summary>
    public bool[] Fill { get; init; } = [];
    /// <summary>Per slot: label text shown instead of the source name.</summary>
    public string?[] Names { get; init; } = [];
}

/// <summary>Recalls a preset at <c>Time</c> ("HH:mm", local) on <c>Days</c> (0 = Sunday; empty = every day).</summary>
public record ScheduleEntry(string Time, string Preset, int[]? Days);

public class Config
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    static readonly string File = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DisplayCast", "config.json");

    public int Port { get; set; } = 8080;
    public string? Password { get; set; }
    public string? Name { get; set; }
    public bool Discovery { get; set; } = true;
    public Dictionary<string, ScreenState> Screens { get; set; } = [];
    public Dictionary<string, Dictionary<string, ScreenState>> Presets { get; set; } = [];
    /// <summary>User layouts. Replaced, never mutated, so the render threads can read it without locking.</summary>
    public Dictionary<string, float[][]> Layouts { get; set; } = [];
    public List<ScheduleEntry> Schedule { get; set; } = [];

    public static Config Load() => System.IO.File.Exists(File) ? JsonSerializer.Deserialize<Config>(System.IO.File.ReadAllText(File), Json)! : new();

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        System.IO.File.WriteAllText(File, JsonSerializer.Serialize(this, Json));
    }
}

/// <summary>Slot rectangles <c>[x, y, w, h]</c> per layout, normalised to 0..1 of the screen.</summary>
public static class Layouts
{
    public const int MaxSlots = 16;

    public static readonly Dictionary<string, float[][]> BuiltIn = new()
    {
        ["full"] = Grid(1, 1), ["2up"] = Grid(2, 1), ["2x2"] = Grid(2, 2), ["3x3"] = Grid(3, 3),
        ["pip"] = [[0, 0, 1, 1], [.68f, .68f, .3f, .3f]],
    };

    public static Dictionary<string, float[][]> All => BuiltIn.Concat(App.Config.Layouts).ToDictionary();
    public static float[][]? Find(string name) => BuiltIn.GetValueOrDefault(name) ?? App.Config.Layouts.GetValueOrDefault(name);
    public static float[][] Get(string name) => Find(name) ?? BuiltIn["full"];

    static float[][] Grid(int cols, int rows) =>
        [.. Enumerable.Range(0, cols * rows).Select(i => new[] { i % cols / (float)cols, i / cols / (float)rows, 1f / cols, 1f / rows })];
}
