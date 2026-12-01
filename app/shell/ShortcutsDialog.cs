using System.Collections.Generic;
using System.Linq;
using Godot;

namespace Gopaint.App.Shell;

/// <summary>
/// Shortcuts dialog: every action by category with its keys / buttons. "Add…" captures the next key, key
/// combination, lone modifier (for hold actions like the eyedropper's Alt) or mouse/pen button (right, middle,
/// back, forward — left paints and the wheel zooms, so they can't be bound). A binding already used elsewhere is
/// taken over only after confirmation. Changes apply at once and are saved to <see cref="AppSettings"/>.
/// </summary>
public partial class ShortcutsDialog : AcceptDialog
{
    private Tree _tree = null!;
    private Button _add = null!, _remove = null!, _reset = null!;
    private AcceptDialog _capture = null!;
    private Label _captureLabel = null!;
    private ConfirmationDialog _conflict = null!;
    private StringName? _capturing;
    private InputEvent? _pending;
    private Key _heldModifier;

    public override void _Ready()
    {
        Title = "Shortcuts";
        OkButtonText = "Close";
        MinSize = new Vector2I(620, 480);
        Size = new Vector2I(680, 600);
        Exclusive = true;

        var root = new VBoxContainer();
        AddChild(root);
        _tree = new Tree
        {
            Columns = 2, HideRoot = true, SizeFlagsVertical = Control.SizeFlags.ExpandFill, ColumnTitlesVisible = true,
            SelectMode = Tree.SelectModeEnum.Row,
        };
        _tree.SetColumnTitle(0, "Action");
        _tree.SetColumnTitle(1, "Keys / buttons");
        _tree.SetColumnExpandRatio(0, 3);
        _tree.SetColumnExpandRatio(1, 2);
        _tree.ItemSelected += UpdateButtons;
        _tree.ItemActivated += StartCapture;
        root.AddChild(_tree);

        var buttons = new HBoxContainer();
        _add = Button("Add key / button…", StartCapture);
        _remove = Button("Remove", RemoveSelectedBinding);
        _reset = Button("Reset", () => { if (Selected() is { } id) { Shortcuts.SetBindings(id, Shortcuts.DefaultBindings(id)); Changed(); } });
        buttons.AddChild(_add);
        buttons.AddChild(_remove);
        buttons.AddChild(_reset);
        buttons.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        buttons.AddChild(Button("Reset all", () => { foreach (var id in Shortcuts.All) Shortcuts.SetBindings(id, Shortcuts.DefaultBindings(id)); Changed(); }));
        root.AddChild(buttons);
        root.AddChild(new Label
        {
            Text = "Double-click an action to add a binding. Hold actions (pan, rotate, eyedropper) act while their key or button is held.",
            AutowrapMode = TextServer.AutowrapMode.WordSmart, Modulate = new Color(1, 1, 1, 0.7f),
            CustomMinimumSize = new Vector2(580, 0), // a wrapping label needs a width, or it wraps every word
        });

        _capture = new AcceptDialog { Title = "Add binding", OkButtonText = "Cancel", Exclusive = true };
        _captureLabel = new Label { HorizontalAlignment = HorizontalAlignment.Center, CustomMinimumSize = new Vector2(360, 70), VerticalAlignment = VerticalAlignment.Center };
        _capture.AddChild(_captureLabel);
        _capture.WindowInput += OnCaptureInput;
        _capture.Canceled += () => _capturing = null;
        _capture.Confirmed += () => _capturing = null;
        AddChild(_capture);

        _conflict = new ConfirmationDialog { Title = "Binding in use", OkButtonText = "Use it here" };
        _conflict.Confirmed += () => { if (_capturing is { } id && _pending is { } e) Bind(id, e, takeOver: true); };
        _conflict.Canceled += () => { _capturing = null; _pending = null; };
        AddChild(_conflict);

        AboutToPopup += Rebuild;
    }

    private static Button Button(string text, System.Action action)
    {
        var b = new Button { Text = text };
        b.Pressed += action;
        return b;
    }

    private void Rebuild()
    {
        var selected = Selected();
        _tree.Clear();
        var root = _tree.CreateItem();
        foreach (var category in ActionRegistry.Categories)
        {
            var actions = ActionRegistry.InCategory(category).ToList();
            if (actions.Count == 0) continue;
            var header = _tree.CreateItem(root);
            header.SetText(0, category);
            header.SetSelectable(0, false);
            header.SetSelectable(1, false);
            header.SetCustomColor(0, new Color(0.6f, 0.75f, 1f));
            foreach (var action in actions)
            {
                var item = _tree.CreateItem(header);
                item.SetText(0, action.Hold ? action.Name + "  (hold)" : action.Name);
                item.SetText(1, Shortcuts.Describe(action.Id));
                if (!Shortcuts.IsDefault(action.Id)) item.SetCustomColor(1, new Color(1f, 0.85f, 0.45f));
                item.SetMetadata(0, action.Id);
                if (selected is not null && action.Id == selected) item.Select(0);
            }
        }
        UpdateButtons();
    }

    private StringName? Selected() =>
        _tree?.GetSelected() is { } item && item.GetMetadata(0).VariantType == Variant.Type.StringName ? item.GetMetadata(0).AsStringName() : null;

    private void UpdateButtons()
    {
        var id = Selected();
        _add.Disabled = id is null;
        _remove.Disabled = id is null || Shortcuts.Bindings(id).Length == 0;
        _reset.Disabled = id is null || Shortcuts.IsDefault(id);
    }

    private void RemoveSelectedBinding()
    {
        if (Selected() is not { } id) return;
        var bindings = Shortcuts.Bindings(id);
        if (bindings.Length == 0) return;
        Shortcuts.RemoveBinding(id, bindings[^1]); // the most recently added
        Changed();
    }

    // ---------------------------------------------------------------- capture

    private void StartCapture()
    {
        if (Selected() is not { } id) return;
        _capturing = id;
        _heldModifier = Key.None;
        _captureLabel.Text = $"{ActionRegistry.Find(id)?.Name}\n\nPress a key or combination, or click with the right / middle /\nback / forward button. A modifier alone (e.g. Alt) works too.";
        _capture.PopupCentered();
    }

    /// <summary>Exposed for dev automation: feeds an event to the capture as if the user pressed it.</summary>
    internal void Capture(StringName action, InputEvent e)
    {
        _capturing = action;
        Offer(e);
    }

    private void OnCaptureInput(InputEvent e)
    {
        if (_capturing is null) return;
        switch (e)
        {
            case InputEventKey { Pressed: true, Echo: false } k when k.Keycode == Key.Escape && !k.CtrlPressed && !k.AltPressed && !k.ShiftPressed:
                _capture.Hide();
                _capturing = null;
                break;
            case InputEventKey { Pressed: true, Echo: false } k when IsModifier(k.Keycode):
                _heldModifier = k.Keycode; // bind it alone if it is released without another key
                break;
            case InputEventKey { Pressed: true, Echo: false } k:
                _heldModifier = Key.None;
                Offer(Shortcuts.Key(k.Keycode, k.CtrlPressed, k.ShiftPressed, k.AltPressed));
                break;
            case InputEventKey { Pressed: false } k when k.Keycode == _heldModifier && _heldModifier != Key.None:
                _heldModifier = Key.None;
                Offer(Shortcuts.Key(k.Keycode));
                break;
            case InputEventMouseButton { Pressed: true } mb when Shortcuts.IsBindableButton(mb.ButtonIndex):
                Offer(Shortcuts.Mouse(mb.ButtonIndex, mb.CtrlPressed, mb.ShiftPressed, mb.AltPressed));
                break;
            default:
                return;
        }
        _capture.SetInputAsHandled();
    }

    private static bool IsModifier(Key k) => k is Key.Ctrl or Key.Shift or Key.Alt or Key.Meta;

    private void Offer(InputEvent e)
    {
        if (_capturing is not { } id) return;
        _capture.Hide();
        var users = Shortcuts.UsersOf(e, except: id);
        if (users.Count == 0)
        {
            Bind(id, e, takeOver: false);
            return;
        }
        _pending = e;
        string names = string.Join(", ", users.Select(u => $"“{ActionRegistry.Find(u)?.Name ?? u.ToString()}”"));
        _conflict.DialogText = $"{Shortcuts.Describe(e)} is used by {names}.\nUse it for “{ActionRegistry.Find(id)?.Name}” instead?";
        _conflict.PopupCentered();
    }

    private void Bind(StringName id, InputEvent e, bool takeOver)
    {
        if (takeOver) foreach (var other in Shortcuts.UsersOf(e, except: id)) Shortcuts.RemoveBinding(other, e);
        if (!Shortcuts.Bindings(id).Any(b => Shortcuts.Same(b, e)))
            Shortcuts.SetBindings(id, Shortcuts.Bindings(id).Append(e).ToList());
        _capturing = null;
        _pending = null;
        Changed();
    }

    private void Changed()
    {
        AppState.Instance.SaveSettings();
        if (Visible) Rebuild();
    }
}
