using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

namespace Gopaint.App.Shell;

/// <summary>
/// Menu bar built from <see cref="ActionRegistry"/>: one menu per category (hold actions excluded), plus the Window
/// menu (panel visibility, "Dock … in" submenus, Reset layout, Shortcuts…). Each item shows its action's current
/// binding with the shortcut's own activation disabled, so the single dispatcher in <see cref="Main"/> stays the
/// only thing that runs actions from keys. Enabled / checked states are refreshed whenever a menu opens.
/// </summary>
public partial class MainMenu : MenuBar
{
    private static readonly string[] Menus = { "File", "Edit", "Tools", "Image", "Layer", "Frame", "View" };

    /// <summary>File → Open Recent: the list to show and what picking one does (set by <see cref="Main"/>).</summary>
    public static Func<IReadOnlyList<string>>? RecentFiles { get; set; }
    public static Action<string>? OpenRecent { get; set; }
    private const int PanelIdBase = 10000, DockIdBase = 20000;

    private readonly DockShell _shell;
    private readonly Dictionary<PopupMenu, List<StringName?>> _items = new(); // per menu: index → action (null = separator)

    public MainMenu(DockShell shell) => _shell = shell;

    public override void _Ready()
    {
        Name = "MenuBar";
        PreferGlobalMenu = false;
        Flat = true;
        foreach (var category in Menus) AddActionMenu(category);
        AddWindowMenu();
    }

    private void AddActionMenu(string category)
    {
        var menu = new PopupMenu { Name = category };
        var ids = new List<StringName?>();
        string? group = null;
        foreach (var action in ActionRegistry.InCategory(category).Where(a => !a.Hold))
        {
            if (group is not null && GroupOf(action) != group) { menu.AddSeparator(); ids.Add(null); }
            group = GroupOf(action);
            AddActionItem(menu, ids, action);
            if (action.Id == Shortcuts.FileOpen) AddRecentSubmenu(menu, ids);
        }
        menu.IdPressed += id => { if (ids[(int)id] is { } action) ActionRegistry.Run(action); }; // null: the Open Recent submenu item
        menu.AboutToPopup += () => RefreshItems(menu, ids);
        _items[menu] = ids;
        AddChild(menu);
    }

    /// <summary>Separator groups within a menu: a separator goes wherever consecutive actions' groups differ.</summary>
    private static string GroupOf(AppAction a) => a.Group ?? "";

    private static void AddActionItem(PopupMenu menu, List<StringName?> ids, AppAction action)
    {
        int id = ids.Count;
        if (action.Checked is not null) menu.AddCheckItem(action.Name, id);
        else menu.AddItem(action.Name, id);
        ids.Add(action.Id);
    }

    private static void RefreshItems(PopupMenu menu, List<StringName?> ids)
    {
        for (int i = 0; i < menu.ItemCount; i++)
        {
            int id = menu.GetItemId(i);
            if (id < 0 || id >= ids.Count || ids[id] is not { } actionId || ActionRegistry.Find(actionId) is not { } action) continue;
            menu.SetItemDisabled(i, !action.IsEnabled);
            if (action.Checked is { } isChecked) menu.SetItemChecked(i, isChecked());
            var events = new Godot.Collections.Array(Shortcuts.Bindings(actionId).Where(e => e is InputEventKey).Select(e => (Variant)e));
            if (events.Count > 0)
            {
                menu.SetItemShortcut(i, new Shortcut { Events = events }, false);
                menu.SetItemShortcutDisabled(i, true); // shown only; Main's dispatcher runs it
            }
            else menu.SetItemShortcut(i, null!, false);
        }
    }

    private static void AddRecentSubmenu(PopupMenu menu, List<StringName?> ids)
    {
        var recent = new PopupMenu { Name = "Recent" };
        menu.AddChild(recent);
        menu.AddSubmenuNodeItem("Open Recent", recent, ids.Count);
        ids.Add(null);
        var paths = new List<string>();
        recent.AboutToPopup += () =>
        {
            recent.Clear();
            paths.Clear();
            paths.AddRange(RecentFiles?.Invoke() ?? Array.Empty<string>());
            for (int i = 0; i < paths.Count; i++) recent.AddItem($"{System.IO.Path.GetFileNameWithoutExtension(paths[i])}   —   {paths[i]}", i);
            if (paths.Count == 0) { recent.AddItem("(no recent files)", -1); recent.SetItemDisabled(0, true); }
        };
        recent.IdPressed += id => { if (id >= 0 && id < paths.Count) OpenRecent?.Invoke(paths[(int)id]); };
    }

    private void AddWindowMenu()
    {
        var menu = new PopupMenu { Name = "Window" };
        var ids = new List<StringName?>();
        var dock = new PopupMenu { Name = "Dock" };
        menu.AddChild(dock);
        var targets = DockShell.DockTargets;

        for (int p = 0; p < DockShell.PanelDefs.Length; p++)
            menu.AddCheckItem(DockShell.PanelDefs[p].Title, PanelIdBase + p);
        menu.AddSeparator();
        menu.AddSubmenuNodeItem("Dock panel in", dock);
        // One submenu per panel listing every section: Dock panel in ▸ Colour ▸ Right, top.
        var perPanel = new PopupMenu[DockShell.PanelDefs.Length];
        for (int p = 0; p < DockShell.PanelDefs.Length; p++)
        {
            int panel = p;
            var sub = perPanel[p] = new PopupMenu { Name = "Dock" + DockShell.PanelDefs[p].Id };
            dock.AddChild(sub);
            dock.AddSubmenuNodeItem(DockShell.PanelDefs[p].Title, sub);
            for (int t = 0; t < targets.Length; t++) sub.AddRadioCheckItem(targets[t].Label, DockIdBase + t);
            sub.IdPressed += id => _shell.MovePanel(DockShell.PanelDefs[panel].Id, targets[(int)id - DockIdBase].Section);
        }
        menu.AddSeparator();
        foreach (var action in ActionRegistry.InCategory("Window").Where(a => !a.Hold))
        {
            menu.AddItem(action.Name, ids.Count);
            ids.Add(action.Id);
        }

        menu.IdPressed += id =>
        {
            if (id >= PanelIdBase) { var pid = DockShell.PanelDefs[id - PanelIdBase].Id; _shell.SetPanelVisible(pid, !_shell.IsPanelVisible(pid)); }
            else ActionRegistry.Run(ids[(int)id]!);
        };
        menu.AboutToPopup += () =>
        {
            for (int p = 0; p < DockShell.PanelDefs.Length; p++)
            {
                menu.SetItemChecked(menu.GetItemIndex(PanelIdBase + p), _shell.IsPanelVisible(DockShell.PanelDefs[p].Id));
                string current = _shell.AreaOf(DockShell.PanelDefs[p].Id);
                for (int t = 0; t < targets.Length; t++)
                    perPanel[p].SetItemChecked(perPanel[p].GetItemIndex(DockIdBase + t), current == targets[t].Section);
            }
            RefreshItems(menu, ids);
        };
        AddChild(menu);
    }
}
