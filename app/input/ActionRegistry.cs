using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

namespace Gopaint.App;

/// <summary>One user command: what it's called, where it's listed, and what it does.</summary>
/// <param name="Id">Input Map action (see <see cref="Shortcuts"/>).</param>
/// <param name="Hold">Acts while its key/button is held (pan, rotate, pick) instead of on press.</param>
/// <param name="Echo">Repeats while the key is held down.</param>
/// <param name="Enabled">Null = always available.</param>
/// <param name="Checked">For toggles shown with a check mark in menus.</param>
/// <param name="Group">Menu separator group within the category (a separator goes between different groups).</param>
public sealed record AppAction(StringName Id, string Name, string Category, Action? Run, Func<bool>? Enabled = null,
    bool Hold = false, bool Echo = false, Func<bool>? Checked = null, string? Group = null)
{
    public bool IsEnabled => Enabled?.Invoke() ?? true;
}

/// <summary>
/// Every command the user can bind or find in a menu. The single dispatcher for keys and canvas buttons, the menu
/// bar and the Shortcuts dialog all read from here, so a new command is added in one place (plus its id and
/// default binding in <see cref="Shortcuts"/>).
/// </summary>
public static class ActionRegistry
{
    private static readonly List<AppAction> Actions = new();

    /// <summary>Category order for menus and the Shortcuts dialog.</summary>
    public static readonly string[] Categories = { "File", "Edit", "Tools", "Layer", "Frame", "View", "Canvas", "Window" };

    public static IReadOnlyList<AppAction> All => Actions;

    public static void Add(AppAction action)
    {
        Actions.RemoveAll(a => a.Id == action.Id);
        Actions.Add(action);
    }

    public static AppAction? Find(StringName id) => Actions.FirstOrDefault(a => a.Id == id);

    public static IEnumerable<AppAction> InCategory(string category) => Actions.Where(a => a.Category == category);

    /// <summary>Runs the action if it is available. Returns whether it ran.</summary>
    public static bool Run(StringName id)
    {
        if (Find(id) is not { Run: { } run } action || !action.IsEnabled) return false;
        run();
        return true;
    }

    /// <summary>
    /// Runs the first press action whose binding matches <paramref name="e"/> exactly (so Ctrl+Z never also fires
    /// Ctrl+Shift+Z). Hold actions are ignored here — the canvas polls or drags them. Returns whether one matched.
    /// </summary>
    public static bool Dispatch(InputEvent e)
    {
        foreach (var a in Actions)
        {
            if (a.Hold || a.Run is null || !e.IsActionPressed(a.Id, allowEcho: a.Echo, exactMatch: true)) continue;
            if (a.IsEnabled) a.Run();
            return true; // matched: consume it even when unavailable, so it doesn't fall through to another action
        }
        return false;
    }

    /// <summary>The hold action bound to this exact button event, if any.</summary>
    public static AppAction? HoldFor(InputEventMouseButton e) =>
        Actions.FirstOrDefault(a => a.Hold && InputMap.EventIsAction(e, a.Id, exactMatch: true));
}
