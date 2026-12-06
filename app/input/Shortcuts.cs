using System.Collections.Generic;
using System.Linq;
using Godot;

// Namespace deliberately not "Gopaint.App.Input": that would shadow Godot.Input inside Gopaint.App.*.
namespace Gopaint.App;

/// <summary>
/// Input Map actions (<c>gp_*</c>) and their default bindings. The Input Map is the runtime source of truth: it is
/// filled with the defaults, then the user's overrides (<see cref="AppSettings"/>) replace whole actions.
/// Bindings may be keys or mouse/pen buttons (right, middle, X1, X2), each with modifiers. What each action
/// <i>does</i> lives in <see cref="ActionRegistry"/>.
/// </summary>
public static class Shortcuts
{
    public static readonly StringName FileNew = "gp_file_new";
    public static readonly StringName FileOpen = "gp_file_open";
    public static readonly StringName FileSave = "gp_file_save";
    public static readonly StringName FileSaveAs = "gp_file_save_as";
    public static readonly StringName FileImport = "gp_file_import";
    public static readonly StringName FileQuit = "gp_file_quit";
    public static readonly StringName Undo = "gp_undo";
    public static readonly StringName Redo = "gp_redo";
    public static readonly StringName ToolBrush = "gp_tool_brush";
    public static readonly StringName ToolEraser = "gp_tool_eraser";
    public static readonly StringName ToolFill = "gp_tool_fill";
    public static readonly StringName ToolEyedropper = "gp_tool_eyedropper";
    public static readonly StringName ToolMove = "gp_tool_move";
    public static readonly StringName ToolTransform = "gp_tool_transform";
    public static readonly StringName ToolCrop = "gp_tool_crop";
    public static readonly StringName LayerMirrorH = "gp_layer_mirror_h";
    public static readonly StringName LayerMirrorV = "gp_layer_mirror_v";
    public static readonly StringName LayerRotateCw = "gp_layer_rotate_cw";
    public static readonly StringName LayerRotateCcw = "gp_layer_rotate_ccw";
    public static readonly StringName ImageCanvasSize = "gp_image_canvas_size";
    public static readonly StringName ImageTrim = "gp_image_trim";
    public static readonly StringName ColorSwap = "gp_color_swap";
    public static readonly StringName BrushSmaller = "gp_brush_smaller";
    public static readonly StringName BrushLarger = "gp_brush_larger";
    public static readonly StringName StabilizerCycle = "gp_stabilizer_cycle";
    public static readonly StringName ViewFit = "gp_view_fit";
    public static readonly StringName View100 = "gp_view_100";
    public static readonly StringName ViewResetRotation = "gp_view_reset_rotation";
    public static readonly StringName LayerNew = "gp_layer_new";
    public static readonly StringName LayerDuplicate = "gp_layer_duplicate";
    public static readonly StringName LayerDelete = "gp_layer_delete";
    public static readonly StringName LayerClip = "gp_layer_clip";
    public static readonly StringName LayerAlphaLock = "gp_layer_alpha_lock";
    public static readonly StringName LayerToggleVisible = "gp_layer_toggle_visible";
    public static readonly StringName LayerSelectUp = "gp_layer_select_up";
    public static readonly StringName LayerSelectDown = "gp_layer_select_down";
    public static readonly StringName LayerMoveUp = "gp_layer_move_up";
    public static readonly StringName LayerMoveDown = "gp_layer_move_down";
    public static readonly StringName LayerMergeDown = "gp_merge_down";
    public static readonly StringName LayerMergeSelected = "gp_merge_selected";
    public static readonly StringName LayerFlattenGroup = "gp_flatten_group";
    public static readonly StringName FileExport = "gp_file_export";
    public static readonly StringName FileExportImage = "gp_file_export_image";
    public static readonly StringName FileImportVideo = "gp_file_import_video";
    public static readonly StringName FileImportAudio = "gp_file_import_audio";
    public static readonly StringName LayerNewGroup = "gp_layer_new_group";
    public static readonly StringName LayerGroup = "gp_layer_group";
    public static readonly StringName LayerUngroup = "gp_layer_ungroup";
    public static readonly StringName FramePrev = "gp_frame_prev";
    public static readonly StringName FrameNext = "gp_frame_next";
    public static readonly StringName KeyPrev = "gp_key_prev";
    public static readonly StringName KeyNext = "gp_key_next";
    public static readonly StringName PlayToggle = "gp_play_toggle";
    public static readonly StringName OnionToggle = "gp_onion_toggle";
    public static readonly StringName AutoKeyToggle = "gp_autokey_toggle";
    public static readonly StringName AutoKeyBlank = "gp_autokey_blank";
    public static readonly StringName AutoKeyDuplicate = "gp_autokey_duplicate";
    public static readonly StringName DrawingNew = "gp_drawing_new";
    public static readonly StringName DrawingDuplicate = "gp_drawing_duplicate";
    public static readonly StringName FrameInsert = "gp_frame_insert";
    public static readonly StringName FrameDelete = "gp_frame_delete";
    public static readonly StringName KeyRemove = "gp_key_remove";
    public static readonly StringName ShortcutsDialog = "gp_shortcuts_dialog";
    public static readonly StringName LayoutReset = "gp_layout_reset";
    /// <summary>Held: left-drag pans (or drag with the bound button itself).</summary>
    public static readonly StringName HoldPan = "gp_hold_pan";
    /// <summary>Held: left-drag rotates the view.</summary>
    public static readonly StringName HoldRotate = "gp_hold_rotate";
    /// <summary>Held: left-click / drag picks a colour with any tool.</summary>
    public static readonly StringName HoldPick = "gp_hold_pick";

    private static readonly Dictionary<StringName, InputEvent[]> Defaults = new()
    {
        [FileNew] = new[] { Key(Godot.Key.N, ctrl: true) },
        [FileOpen] = new[] { Key(Godot.Key.O, ctrl: true) },
        [FileSave] = new[] { Key(Godot.Key.S, ctrl: true) },
        [FileSaveAs] = new[] { Key(Godot.Key.S, ctrl: true, shift: true) },
        [FileImport] = new[] { Key(Godot.Key.I, ctrl: true, shift: true) },
        [FileQuit] = new[] { Key(Godot.Key.Q, ctrl: true) },
        [FileExport] = new[] { Key(Godot.Key.E, ctrl: true, shift: true) },
        [FileExportImage] = new InputEvent[0],
        [FileImportVideo] = new InputEvent[0],
        [FileImportAudio] = new InputEvent[0],
        [Undo] = new[] { Key(Godot.Key.Z, ctrl: true) },
        [Redo] = new[] { Key(Godot.Key.Z, ctrl: true, shift: true), Key(Godot.Key.Y, ctrl: true) },
        [ToolBrush] = new[] { Key(Godot.Key.B) },
        [ToolEraser] = new[] { Key(Godot.Key.E) },
        [ToolFill] = new[] { Key(Godot.Key.G) }, // Ctrl+Alt+G (clip) is a different exact match
        [ToolEyedropper] = new[] { Key(Godot.Key.I) },
        // Krita's: T moves, Ctrl+T transforms, C crops.
        [ToolMove] = new[] { Key(Godot.Key.T) },
        [ToolTransform] = new[] { Key(Godot.Key.T, ctrl: true) },
        [ToolCrop] = new[] { Key(Godot.Key.C) },
        [LayerMirrorH] = new InputEvent[0],
        [LayerMirrorV] = new InputEvent[0],
        [LayerRotateCw] = new InputEvent[0],
        [LayerRotateCcw] = new InputEvent[0],
        [ImageCanvasSize] = new[] { Key(Godot.Key.C, ctrl: true, alt: true) },
        [ImageTrim] = new InputEvent[0],
        [ColorSwap] = new[] { Key(Godot.Key.X) },
        [BrushSmaller] = new[] { Key(Godot.Key.Bracketleft) },
        [BrushLarger] = new[] { Key(Godot.Key.Bracketright) },
        [StabilizerCycle] = new[] { Key(Godot.Key.S) },
        [ViewFit] = new[] { Key(Godot.Key.Home) },
        [View100] = new[] { Key(Godot.Key.Key1) },
        [ViewResetRotation] = new[] { Key(Godot.Key.Key5) },
        // Layer keys follow Photoshop/Krita/CSP where they agree.
        [LayerNew] = new[] { Key(Godot.Key.N, ctrl: true, shift: true) },
        [LayerDuplicate] = new[] { Key(Godot.Key.J, ctrl: true) },
        [LayerDelete] = new[] { Key(Godot.Key.Delete, shift: true) },
        [LayerClip] = new[] { Key(Godot.Key.G, ctrl: true, alt: true) },
        [LayerAlphaLock] = new[] { Key(Godot.Key.Slash) },
        [LayerToggleVisible] = new InputEvent[0],
        [LayerSelectUp] = new[] { Key(Godot.Key.Bracketright, alt: true) },
        [LayerSelectDown] = new[] { Key(Godot.Key.Bracketleft, alt: true) },
        [LayerMoveUp] = new[] { Key(Godot.Key.Bracketright, ctrl: true) },
        [LayerMoveDown] = new[] { Key(Godot.Key.Bracketleft, ctrl: true) },
        [LayerMergeDown] = new[] { Key(Godot.Key.E, ctrl: true) }, // plain E is the eraser; exactMatch keeps them apart
        [LayerMergeSelected] = new[] { Key(Godot.Key.E, ctrl: true, alt: true) },
        [LayerFlattenGroup] = new InputEvent[0],
        [LayerNewGroup] = new InputEvent[0],
        [LayerGroup] = new[] { Key(Godot.Key.G, ctrl: true) },
        [LayerUngroup] = new[] { Key(Godot.Key.G, ctrl: true, shift: true) },
        // Timeline. Space stays pan, so playback is Enter.
        [FramePrev] = new[] { Key(Godot.Key.Comma) },
        [FrameNext] = new[] { Key(Godot.Key.Period) },
        [KeyPrev] = new[] { Key(Godot.Key.Comma, alt: true) },
        [KeyNext] = new[] { Key(Godot.Key.Period, alt: true) },
        [PlayToggle] = new[] { Key(Godot.Key.Enter), Key(Godot.Key.KpEnter) },
        [OnionToggle] = new[] { Key(Godot.Key.O) },
        [AutoKeyToggle] = new[] { Key(Godot.Key.K) },
        [AutoKeyBlank] = new InputEvent[0],
        [AutoKeyDuplicate] = new InputEvent[0],
        [DrawingNew] = new[] { Key(Godot.Key.F7) },
        [DrawingDuplicate] = new[] { Key(Godot.Key.F6) },
        [FrameInsert] = new[] { Key(Godot.Key.Equal) },
        [FrameDelete] = new[] { Key(Godot.Key.Minus) },
        [KeyRemove] = new[] { Key(Godot.Key.Delete) }, // Shift+Delete deletes the layer
        [ShortcutsDialog] = new[] { Key(Godot.Key.K, ctrl: true, alt: true) },
        [LayoutReset] = new InputEvent[0],
        [HoldPan] = new InputEvent[] { Key(Godot.Key.Space), Mouse(MouseButton.Middle) },
        [HoldRotate] = new[] { Key(Godot.Key.R) },
        [HoldPick] = new InputEvent[] { Key(Godot.Key.Alt), Mouse(MouseButton.Right) }, // right = pen's lower barrel button
    };

    public static IEnumerable<StringName> All => Defaults.Keys;

    /// <summary>Creates every action with its default bindings.</summary>
    public static void Register()
    {
        foreach (var (action, events) in Defaults)
        {
            if (!InputMap.HasAction(action)) InputMap.AddAction(action);
            SetBindings(action, events);
        }
    }

    public static InputEvent[] DefaultBindings(StringName action) =>
        Defaults.TryGetValue(action, out var e) ? e.Select(x => (InputEvent)x.Duplicate()).ToArray() : new InputEvent[0];

    public static InputEvent[] Bindings(StringName action) => InputMap.ActionGetEvents(action).ToArray();

    public static void SetBindings(StringName action, IEnumerable<InputEvent> events)
    {
        InputMap.ActionEraseEvents(action);
        foreach (var e in events) InputMap.ActionAddEvent(action, e);
    }

    public static bool IsDefault(StringName action)
    {
        var current = Bindings(action);
        var defaults = DefaultBindings(action);
        return current.Length == defaults.Length && current.All(c => defaults.Any(d => Same(c, d)));
    }

    /// <summary>Actions (other than <paramref name="except"/>) that already use <paramref name="e"/>.</summary>
    public static List<StringName> UsersOf(InputEvent e, StringName? except = null) =>
        All.Where(a => a != except && Bindings(a).Any(b => Same(b, e))).ToList();

    public static void RemoveBinding(StringName action, InputEvent e) =>
        SetBindings(action, Bindings(action).Where(b => !Same(b, e)).ToList());

    /// <summary>Same key or button with the same modifiers.</summary>
    public static bool Same(InputEvent a, InputEvent b) => a switch
    {
        InputEventKey ka when b is InputEventKey kb =>
            (ka.Keycode != Godot.Key.None ? ka.Keycode : ka.PhysicalKeycode) == (kb.Keycode != Godot.Key.None ? kb.Keycode : kb.PhysicalKeycode)
            && SameModifiers(ka, kb),
        InputEventMouseButton ma when b is InputEventMouseButton mb => ma.ButtonIndex == mb.ButtonIndex && SameModifiers(ma, mb),
        _ => false,
    };

    private static bool SameModifiers(InputEventWithModifiers a, InputEventWithModifiers b) =>
        a.CtrlPressed == b.CtrlPressed && a.ShiftPressed == b.ShiftPressed && a.AltPressed == b.AltPressed && a.MetaPressed == b.MetaPressed;

    /// <summary>Readable form: "Ctrl+Z", "Right mouse / pen button", "Alt".</summary>
    public static string Describe(InputEvent e)
    {
        string mods = e is InputEventWithModifiers m
            ? (m.CtrlPressed ? "Ctrl+" : "") + (m.ShiftPressed ? "Shift+" : "") + (m.AltPressed ? "Alt+" : "") + (m.MetaPressed ? "Meta+" : "")
            : "";
        return e switch
        {
            InputEventKey k => mods + KeyName(k.Keycode != Godot.Key.None ? k.Keycode : k.PhysicalKeycode),
            InputEventMouseButton b => mods + b.ButtonIndex switch
            {
                MouseButton.Right => "Right button (pen)",
                MouseButton.Middle => "Middle button",
                MouseButton.Xbutton1 => "Mouse back",
                MouseButton.Xbutton2 => "Mouse forward",
                var other => other.ToString(),
            },
            _ => e.AsText(),
        };
    }

    private static string KeyName(Key k) => k switch
    {
        Godot.Key.Bracketleft => "[",
        Godot.Key.Bracketright => "]",
        Godot.Key.Slash => "/",
        Godot.Key.Comma => ",",
        Godot.Key.Period => ".",
        Godot.Key.Equal => "=",
        Godot.Key.Minus => "-",
        Godot.Key.KpEnter => "Keypad Enter",
        _ => OS.GetKeycodeString(k),
    };

    public static string Describe(StringName action) => string.Join(", ", Bindings(action).Select(Describe));

    /// <summary>Mouse buttons that may be bound (left paints; the wheel zooms).</summary>
    public static bool IsBindableButton(MouseButton b) => b is MouseButton.Right or MouseButton.Middle or MouseButton.Xbutton1 or MouseButton.Xbutton2;

    public static InputEventKey Key(Key key, bool ctrl = false, bool shift = false, bool alt = false) =>
        new() { Keycode = key, CtrlPressed = ctrl, ShiftPressed = shift, AltPressed = alt };

    public static InputEventMouseButton Mouse(MouseButton button, bool ctrl = false, bool shift = false, bool alt = false) =>
        new() { ButtonIndex = button, CtrlPressed = ctrl, ShiftPressed = shift, AltPressed = alt, Pressed = true };
}
