using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Godot;

namespace Gopaint.App;

/// <summary>One saved binding: a key or a mouse/pen button with modifiers.</summary>
public sealed record BindingData(string Kind, long Code, bool Ctrl = false, bool Shift = false, bool Alt = false, bool Meta = false)
{
    public static BindingData? From(InputEvent e) => e switch
    {
        InputEventKey k => new("key", (long)(k.Keycode != Key.None ? k.Keycode : k.PhysicalKeycode), k.CtrlPressed, k.ShiftPressed, k.AltPressed, k.MetaPressed),
        InputEventMouseButton b => new("mouse", (long)b.ButtonIndex, b.CtrlPressed, b.ShiftPressed, b.AltPressed, b.MetaPressed),
        _ => null,
    };

    public InputEvent? ToEvent() => Kind switch
    {
        "key" => new InputEventKey { Keycode = (Key)Code, CtrlPressed = Ctrl, ShiftPressed = Shift, AltPressed = Alt, MetaPressed = Meta },
        "mouse" => new InputEventMouseButton { ButtonIndex = (MouseButton)Code, CtrlPressed = Ctrl, ShiftPressed = Shift, AltPressed = Alt, MetaPressed = Meta, Pressed = true },
        _ => null,
    };
}

/// <summary>Where each panel is docked and how big the areas are.</summary>
public sealed class LayoutData
{
    /// <summary>Area name ("left", "right", "bottom") → panel ids in tab order.</summary>
    public Dictionary<string, List<string>> Areas { get; set; } = new();
    /// <summary>Area name → id of the selected tab.</summary>
    public Dictionary<string, string> Current { get; set; } = new();
    public List<string> Hidden { get; set; } = new();
    /// <summary>Splitter name → split offset.</summary>
    public Dictionary<string, int> Splits { get; set; } = new();
}

/// <summary>Remembered export choices; see <see cref="Gopaint.App.Files.ExportDialog"/>.</summary>
public sealed class ExportPrefs
{
    public string Format { get; set; } = "Gif";
    public float Scale { get; set; } = 1f;
    public bool Transparent { get; set; }
    /// <summary>Background colour as RRGGBB.</summary>
    public string Background { get; set; } = "FFFFFF";
    /// <summary>GIF dithering (<see cref="Gopaint.Core.Export.GifDither"/> name).</summary>
    public string Dither { get; set; } = "None";
    /// <summary>Video quality and encoder speed (<see cref="Gopaint.Core.Export.VideoQuality"/> / <see cref="Gopaint.Core.Export.EncodeSpeed"/> names).</summary>
    public string Quality { get; set; } = "High";
    public string Speed { get; set; } = "Medium";
    /// <summary>Sprite sheet layout (<see cref="Gopaint.Core.Export.SpriteSheetOptions"/>); columns 0 = auto.</summary>
    public int SheetColumns { get; set; }
    public int SheetPadding { get; set; }
    public bool SheetSkipHolds { get; set; } = true;
    public bool SheetTrim { get; set; }
    public bool SheetJson { get; set; } = true;
    public string? Folder { get; set; }
}

/// <summary>
/// Per-user app settings in <c>user://settings.json</c>: dock layout and shortcut overrides (only actions that
/// differ from <see cref="Shortcuts"/>' defaults). Versioned; an unreadable or newer file is ignored, never fatal.
/// Dev automation (<c>--screenshot</c>) runs <see cref="Ephemeral"/>: it neither reads nor writes the file, so demos
/// are reproducible and never touch the user's setup.
/// </summary>
public sealed class AppSettings
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;
    public Dictionary<string, List<BindingData>> Bindings { get; set; } = new();
    public LayoutData? Layout { get; set; }
    /// <summary>Recently opened or saved <c>.gopaint</c> files, newest first.</summary>
    public List<string> RecentFiles { get; set; } = new();
    /// <summary>The last export's choices (null until something was exported).</summary>
    public ExportPrefs? Export { get; set; }
    /// <summary>ffmpeg chosen with "Locate ffmpeg…" (null: look on PATH).</summary>
    public string? FfmpegPath { get; set; }
    /// <summary>Auto-key mode (painting on a held frame keys a new drawing); see <see cref="AppState.AutoKey"/>.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<Gopaint.Core.Model.AutoKeyMode>))]
    public Gopaint.Core.Model.AutoKeyMode AutoKey { get; set; } = Gopaint.Core.Model.AutoKeyMode.Off;
    /// <summary>The mode the auto-key toggle switches on to (Blank or Duplicate).</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<Gopaint.Core.Model.AutoKeyMode>))]
    public Gopaint.Core.Model.AutoKeyMode AutoKeyOnMode { get; set; } = Gopaint.Core.Model.AutoKeyMode.Duplicate;
    /// <summary>Move / Transform act on every drawing of the layers instead of the current frame's.</summary>
    public bool TransformAllDrawings { get; set; }
    [JsonConverter(typeof(JsonStringEnumConverter<Gopaint.Core.Imaging.TransformFilter>))]
    public Gopaint.Core.Imaging.TransformFilter TransformFilter { get; set; } = Gopaint.Core.Imaging.TransformFilter.Bilinear;

    public static bool Ephemeral { get; set; }

    private static string FilePath => ProjectSettings.GlobalizePath("user://settings.json");
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        if (Ephemeral || !File.Exists(FilePath)) return new AppSettings();
        try
        {
            var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json);
            if (s is null || s.Version > CurrentVersion) return new AppSettings();
            return s;
        }
        catch (Exception ex)
        {
            GD.PushWarning($"Ignoring unreadable settings ({FilePath}): {ex.Message}");
            return new AppSettings();
        }
    }

    public void Save()
    {
        if (Ephemeral) return;
        try
        {
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch (Exception ex)
        {
            GD.PushWarning($"Could not save settings ({FilePath}): {ex.Message}");
        }
    }

    /// <summary>Replaces the Input Map bindings of every overridden action.</summary>
    public void ApplyBindings()
    {
        foreach (var (id, list) in Bindings)
            if (InputMap.HasAction(id))
                Shortcuts.SetBindings(id, list.Select(b => b.ToEvent()).OfType<InputEvent>());
    }

    /// <summary>Records the current Input Map: actions still at their defaults are left out.</summary>
    public void CaptureBindings()
    {
        Bindings.Clear();
        foreach (var id in Shortcuts.All)
            if (!Shortcuts.IsDefault(id))
                Bindings[id.ToString()] = Shortcuts.Bindings(id).Select(BindingData.From).OfType<BindingData>().ToList();
    }
}
