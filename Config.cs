using System.Drawing;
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
}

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

    public static Config Load() => System.IO.File.Exists(File) ? JsonSerializer.Deserialize<Config>(System.IO.File.ReadAllText(File), Json)! : new();

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File)!);
        System.IO.File.WriteAllText(File, JsonSerializer.Serialize(this, Json));
    }
}

/// <summary>Slot rectangles per layout, normalised to 0..1 of the screen.</summary>
public static class Layouts
{
    public static readonly Dictionary<string, RectangleF[]> All = new()
    {
        ["full"] = Grid(1, 1), ["2up"] = Grid(2, 1), ["2x2"] = Grid(2, 2), ["3x3"] = Grid(3, 3),
        ["pip"] = [new(0, 0, 1, 1), new(.68f, .68f, .3f, .3f)],
    };

    static RectangleF[] Grid(int cols, int rows) =>
        [.. Enumerable.Range(0, cols * rows).Select(i => new RectangleF(i % cols / (float)cols, i / cols / (float)rows, 1f / cols, 1f / rows))];
}
