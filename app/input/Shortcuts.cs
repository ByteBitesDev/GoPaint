using Godot;

// Namespace deliberately not "Gopaint.App.Input": that would shadow Godot.Input inside Gopaint.App.*.
namespace Gopaint.App;

/// <summary>
/// App-wide Input Map actions, registered from code so they exist without hand-editing project.godot.
/// M6 will load user rebindings over these defaults.
/// </summary>
public static class Shortcuts
{
    public static readonly StringName Undo = "gp_undo";
    public static readonly StringName Redo = "gp_redo";
    public static readonly StringName ToolBrush = "gp_tool_brush";
    public static readonly StringName ToolEraser = "gp_tool_eraser";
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
    public static readonly StringName LayerSelectUp = "gp_layer_select_up";
    public static readonly StringName LayerSelectDown = "gp_layer_select_down";
    public static readonly StringName LayerMoveUp = "gp_layer_move_up";
    public static readonly StringName LayerMoveDown = "gp_layer_move_down";
    /// <summary>Held: left-drag pans.</summary>
    public static readonly StringName HoldPan = "gp_hold_pan";
    /// <summary>Held: left-drag rotates the view.</summary>
    public static readonly StringName HoldRotate = "gp_hold_rotate";

    public static void Register()
    {
        Add(Undo, Key(Godot.Key.Z, ctrl: true));
        Add(Redo, Key(Godot.Key.Z, ctrl: true, shift: true), Key(Godot.Key.Y, ctrl: true));
        Add(ToolBrush, Key(Godot.Key.B));
        Add(ToolEraser, Key(Godot.Key.E));
        Add(BrushSmaller, Key(Godot.Key.Bracketleft));
        Add(BrushLarger, Key(Godot.Key.Bracketright));
        Add(StabilizerCycle, Key(Godot.Key.S));
        Add(ViewFit, Key(Godot.Key.Home));
        Add(View100, Key(Godot.Key.Key1));
        Add(ViewResetRotation, Key(Godot.Key.Key5));
        // Layer keys follow Photoshop/Krita/CSP where they agree.
        Add(LayerNew, Key(Godot.Key.N, ctrl: true, shift: true));
        Add(LayerDuplicate, Key(Godot.Key.J, ctrl: true));
        Add(LayerDelete, Key(Godot.Key.Delete, shift: true));
        Add(LayerClip, Key(Godot.Key.G, ctrl: true, alt: true));
        Add(LayerAlphaLock, Key(Godot.Key.Slash));
        Add(LayerSelectUp, Key(Godot.Key.Bracketright, alt: true));
        Add(LayerSelectDown, Key(Godot.Key.Bracketleft, alt: true));
        Add(LayerMoveUp, Key(Godot.Key.Bracketright, ctrl: true));
        Add(LayerMoveDown, Key(Godot.Key.Bracketleft, ctrl: true));
        Add(HoldPan, Key(Godot.Key.Space));
        Add(HoldRotate, Key(Godot.Key.R));
    }

    private static void Add(StringName action, params InputEvent[] events)
    {
        if (InputMap.HasAction(action)) return;
        InputMap.AddAction(action);
        foreach (var e in events) InputMap.ActionAddEvent(action, e);
    }

    private static InputEventKey Key(Key key, bool ctrl = false, bool shift = false, bool alt = false) =>
        new() { Keycode = key, CtrlPressed = ctrl, ShiftPressed = shift, AltPressed = alt };
}
