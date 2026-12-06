using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using Gopaint.Core.Imaging;
using Gopaint.Core.IO;
using Gopaint.Core.Model;

namespace Gopaint.App.Files;

/// <summary>
/// File commands and their dialogs: New, Open (a <c>.gopaint</c> or an image), Open Recent, Save, Save As, Import
/// image as layer, Quit — plus the "save changes?" guard, the window title, and crash recovery.
/// <para>
/// Saving captures a <see cref="DocumentSnapshot"/> and the history's <see cref="Gopaint.Core.History.CommandHistory.StateToken"/>
/// on the main thread, then writes on a worker thread: the user can keep painting, and only the state that was
/// captured is marked saved. Loading also runs on a worker thread. One file operation at a time (<see cref="IsBusy"/>).
/// </para>
/// <para>
/// Recovery: every two minutes, if the document has unsaved changes it didn't autosave yet, a copy goes to
/// <c>user://recovery/</c> (never over the user's file). A successful save or "Don't save" deletes it; at startup a
/// leftover copy means the app didn't close normally, and the user is offered to restore it.
/// </para>
/// </summary>
public partial class FileController : Node
{
    public static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".webp" };
    private const int MaxImageSide = 8192;
    private const int MaxRecent = 10;
    private const double AutosaveSeconds = 120;

    private sealed record RecoveryInfo(string? OriginalPath, DateTime SavedAt);

    private AppState _app = null!;
    private FileDialog _openDialog = null!, _saveDialog = null!, _importDialog = null!;
    private ConfirmationDialog _unsaved = null!, _restore = null!;
    private AcceptDialog _error = null!;
    private NewDocumentDialog _new = null!;
    private Action? _afterUnsaved;
    private TaskCompletionSource<string?>? _savePick;
    private string? _suggestedPath;
    private long _autosavedToken = long.MinValue;
    private string? _recoveryDirOverride;

    public string? FilePath { get; private set; }
    public bool IsBusy { get; private set; }
    /// <summary>"Saving…" / "Opening…" while a file operation runs.</summary>
    public string? BusyText { get; private set; }
    public string DisplayName => FilePath is null ? "Untitled" : Path.GetFileNameWithoutExtension(FilePath);
    public IReadOnlyList<string> RecentFiles => _app.Settings.RecentFiles;

    /// <summary>File path, busy state or dirty state changed (title / status line).</summary>
    public event Action? Changed;

    public override void _Ready()
    {
        _app = AppState.Instance;
        foreach (var arg in OS.GetCmdlineUserArgs())
            if (arg.StartsWith("--recovery-dir=")) _recoveryDirOverride = arg["--recovery-dir=".Length..];

        _openDialog = MakeFileDialog(FileDialog.FileModeEnum.OpenFile, "Open",
            "*.gopaint ; Gopaint project", "*.png, *.jpg, *.jpeg, *.webp ; Images");
        _openDialog.FileSelected += p => _ = OpenPathAsync(p);
        _importDialog = MakeFileDialog(FileDialog.FileModeEnum.OpenFile, "Import image as layer", "*.png, *.jpg, *.jpeg, *.webp ; Images");
        _importDialog.FileSelected += p => ImportImageAt(p);
        _saveDialog = MakeFileDialog(FileDialog.FileModeEnum.SaveFile, "Save as", "*.gopaint ; Gopaint project");
        _saveDialog.FileSelected += p => _savePick?.TrySetResult(p);
        _saveDialog.Canceled += () => _savePick?.TrySetResult(null);

        _unsaved = new ConfirmationDialog { Title = "Unsaved changes", OkButtonText = "Save", CancelButtonText = "Cancel" };
        _unsaved.AddButton("Don't save", right: true, action: "discard");
        _unsaved.CustomAction += action =>
        {
            if (action != "discard") return;
            _unsaved.Hide();
            DeleteRecovery();
            RunAfterUnsaved();
        };
        _unsaved.Confirmed += async () =>
        {
            if (await Save()) RunAfterUnsaved();
            else _afterUnsaved = null;
        };
        _unsaved.Canceled += () => _afterUnsaved = null;
        AddChild(_unsaved);

        _restore = new ConfirmationDialog { Title = "Restore unsaved work?", OkButtonText = "Restore", CancelButtonText = "Discard" };
        _restore.Confirmed += () => _ = RestoreRecoveryAsync();
        _restore.Canceled += DeleteRecovery;
        AddChild(_restore);

        _error = new AcceptDialog { Title = "Gopaint" };
        AddChild(_error);

        _new = new NewDocumentDialog();
        _new.Accepted += s => OpenNewDocument(s.Build());
        AddChild(_new);

        var autosave = new Timer { WaitTime = AutosaveSeconds, Autostart = RecoveryEnabled };
        autosave.Timeout += () => _ = AutosaveNow();
        AddChild(autosave);

        _app.StateChanged += UpdateTitle;
        _app.DocumentChanged += UpdateTitle;
        UpdateTitle();
    }

    public override void _Notification(int what)
    {
        if (what == NotificationPredelete && _app is not null)
        {
            _app.StateChanged -= UpdateTitle;
            _app.DocumentChanged -= UpdateTitle;
        }
    }

    private FileDialog MakeFileDialog(FileDialog.FileModeEnum mode, string title, params string[] filters)
    {
        var d = new FileDialog
        {
            FileMode = mode, Access = FileDialog.AccessEnum.Filesystem, UseNativeDialog = true, Title = title,
            Filters = filters, Size = new Vector2I(820, 560),
        };
        AddChild(d);
        return d;
    }

    private void UpdateTitle()
    {
        if (!IsInsideTree()) return;
        GetWindow().Title = $"{DisplayName}{(_app.History.IsDirty ? " *" : "")} — Gopaint";
        Changed?.Invoke();
    }

    private void SetBusy(string? text)
    {
        IsBusy = text is not null;
        BusyText = text;
        Changed?.Invoke();
    }

    private void ShowError(string title, string message)
    {
        _error.Title = title;
        _error.DialogText = message;
        _error.PopupCentered();
    }

    // ---------------------------------------------------------------- unsaved-changes guard

    /// <summary>Runs <paramref name="then"/> now, or after the user saved or discarded unsaved changes.</summary>
    public void Guarded(Action then)
    {
        if (!_app.History.IsDirty)
        {
            then();
            return;
        }
        _afterUnsaved = then;
        _unsaved.DialogText = $"Save changes to “{DisplayName}” first?";
        _unsaved.PopupCentered();
    }

    private void RunAfterUnsaved()
    {
        var then = _afterUnsaved;
        _afterUnsaved = null;
        then?.Invoke();
    }

    /// <summary>Window close / File → Quit: asks about unsaved changes, then quits.</summary>
    public void RequestQuit(Action beforeQuit) => Guarded(() =>
    {
        DeleteRecovery();
        beforeQuit();
        GetTree().Quit();
    });

    // ---------------------------------------------------------------- new / open

    public void New() => Guarded(() => _new.PopupCentered());

    private void OpenNewDocument(Document doc)
    {
        _app.OpenDocument(doc);
        FilePath = null;
        _suggestedPath = null;
        UpdateTitle();
    }

    public void Open() => Guarded(() => _openDialog.PopupCentered());

    /// <summary>Opens <paramref name="path"/> after the unsaved-changes guard (Open Recent, a dropped file).</summary>
    public void OpenRecent(string path) => Guarded(() => _ = OpenPathAsync(path));

    /// <summary>Opens a <c>.gopaint</c> file, or an image as a new untitled document. Returns whether it opened.</summary>
    public async Task<bool> OpenPathAsync(string path)
    {
        if (IsBusy) return false;
        if (IsImage(path)) return OpenImageAsDocument(path);
        SetBusy($"Opening {Path.GetFileName(path)}…");
        try
        {
            var doc = await Task.Run(() => GopaintFile.LoadFromPath(path));
            _app.OpenDocument(doc);
            FilePath = path;
            _suggestedPath = null;
            AddRecent(path);
            return true;
        }
        catch (Exception ex) when (ex is GopaintFormatException or IOException or UnauthorizedAccessException)
        {
            ShowError($"Couldn't open “{Path.GetFileName(path)}”", ex.Message);
            return false;
        }
        finally
        {
            SetBusy(null);
            UpdateTitle();
        }
    }

    public static bool IsImage(string path) => ImageExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    private bool OpenImageAsDocument(string path)
    {
        if (!TryLoadImage(path, out var px, out int w, out int h)) return false;
        var doc = new DocumentBuilder(w, h).AddRasterLayer(Path.GetFileNameWithoutExtension(path), 1f, px).Build();
        OpenNewDocument(doc);
        _suggestedPath = Path.ChangeExtension(path, GopaintFile.Extension);
        _app.History.MarkUnsaved(); // the picture isn't a .gopaint yet
        return true;
    }

    /// <summary>Loads an image as straight-alpha RGBA (Rgba.Pack layout), or shows why it can't.</summary>
    private bool TryLoadImage(string path, out uint[] pixels, out int width, out int height)
    {
        pixels = Array.Empty<uint>();
        width = height = 0;
        var image = Image.LoadFromFile(path);
        if (image is null || image.IsEmpty())
        {
            ShowError($"Couldn't open “{Path.GetFileName(path)}”", "The image could not be read.");
            return false;
        }
        if (image.GetWidth() > MaxImageSide || image.GetHeight() > MaxImageSide)
        {
            ShowError($"“{Path.GetFileName(path)}” is too large", $"Images up to {MaxImageSide} × {MaxImageSide} pixels are supported.");
            return false;
        }
        image.Convert(Image.Format.Rgba8);
        width = image.GetWidth();
        height = image.GetHeight();
        var bytes = image.GetData();
        pixels = new uint[width * height];
        Buffer.BlockCopy(bytes, 0, pixels, 0, pixels.Length * 4); // RGBA bytes = R in the low byte, as Rgba.Pack
        return true;
    }

    public void ImportImage() => _importDialog.PopupCentered();

    /// <summary>
    /// Adds the image at <paramref name="path"/> as a new layer keyed at <paramref name="frame"/> (default: the
    /// current frame). Returns whether it was added (a failure is shown).
    /// </summary>
    public bool ImportImageAt(string path, int? frame = null)
    {
        if (!TryLoadImage(path, out var px, out int w, out int h)) return false;
        return _app.ImportImageLayer(px, w, h, Path.GetFileNameWithoutExtension(path), frame);
    }

    // ---------------------------------------------------------------- save

    public Task<bool> Save() => FilePath is { } path ? SaveToAsync(path) : SaveAs();

    public async Task<bool> SaveAs()
    {
        if (IsBusy) return false;
        string suggestion = _suggestedPath ?? FilePath ?? Path.Combine(OS.GetSystemDir(OS.SystemDir.Documents), "Untitled" + GopaintFile.Extension);
        _saveDialog.CurrentDir = Path.GetDirectoryName(suggestion) ?? "";
        _saveDialog.CurrentFile = Path.GetFileName(suggestion);
        _savePick = new TaskCompletionSource<string?>();
        _saveDialog.PopupCentered();
        var picked = await _savePick.Task;
        _savePick = null;
        if (picked is null) return false;
        if (!picked.EndsWith(GopaintFile.Extension, StringComparison.OrdinalIgnoreCase)) picked += GopaintFile.Extension;
        return await SaveToAsync(picked);
    }

    /// <summary>Saves to <paramref name="path"/> in the background; on success it becomes the document's file.</summary>
    public async Task<bool> SaveToAsync(string path)
    {
        if (IsBusy || _app.Document is not { } doc) return false;
        _app.FinishPending(); // a transform / crop on screen is what the user expects to be saved
        var snapshot = DocumentSnapshot.Capture(doc);
        long token = _app.History.StateToken;
        var extras = new Dictionary<string, byte[]> { ["thumbnail.png"] = ThumbnailPng(doc) };
        SetBusy($"Saving {Path.GetFileName(path)}…");
        try
        {
            await Task.Run(() => GopaintFile.SaveToPath(path, snapshot, extras));
            FilePath = path;
            _suggestedPath = null;
            _app.History.MarkSaved(token);
            AddRecent(path);
            DeleteRecovery();
            return true;
        }
        catch (Exception ex)
        {
            ShowError($"Couldn't save “{Path.GetFileName(path)}”", ex.Message);
            return false;
        }
        finally
        {
            SetBusy(null);
            UpdateTitle();
        }
    }

    /// <summary>Frame 1 of the picture, at most 256 px, as PNG (stored in the file for future galleries).</summary>
    private static byte[] ThumbnailPng(Document doc)
    {
        var (premul, w, h) = Thumbnail.RenderFrame(doc, 0, 256, 256);
        var bytes = new byte[w * h * 4];
        for (int i = 0; i < premul.Length; i++) BitConverter.TryWriteBytes(bytes.AsSpan(i * 4), Rgba.Unpremultiply(premul[i]));
        return Image.CreateFromData(w, h, false, Image.Format.Rgba8, bytes).SavePngToBuffer();
    }

    // ---------------------------------------------------------------- recent files

    private void AddRecent(string path)
    {
        var list = _app.Settings.RecentFiles;
        list.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        list.Insert(0, path);
        if (list.Count > MaxRecent) list.RemoveRange(MaxRecent, list.Count - MaxRecent);
        _app.SaveSettings();
    }

    /// <summary>Recent files that still exist (missing ones are dropped from the list).</summary>
    public IReadOnlyList<string> ExistingRecentFiles()
    {
        int before = _app.Settings.RecentFiles.Count;
        _app.Settings.RecentFiles.RemoveAll(p => !System.IO.File.Exists(p));
        if (_app.Settings.RecentFiles.Count != before) _app.SaveSettings();
        return _app.Settings.RecentFiles;
    }

    // ---------------------------------------------------------------- recovery

    /// <summary>Dev runs never autosave into the user's folder unless given their own <c>--recovery-dir</c>.</summary>
    private bool RecoveryEnabled => !AppSettings.Ephemeral || _recoveryDirOverride is not null;

    private string RecoveryDir => _recoveryDirOverride ?? ProjectSettings.GlobalizePath("user://recovery");
    private string RecoveryFile => Path.Combine(RecoveryDir, "recovery" + GopaintFile.Extension);
    private string RecoveryInfoFile => Path.Combine(RecoveryDir, "recovery.json");

    /// <summary>Writes the recovery copy if there are unsaved changes not autosaved yet. Returns whether it wrote one.</summary>
    public async Task<bool> AutosaveNow()
    {
        if (!RecoveryEnabled || IsBusy || _app.IsStroking || _app.Document is not { } doc || !_app.History.IsDirty) return false;
        long token = _app.History.StateToken;
        if (token == _autosavedToken) return false;
        var snapshot = DocumentSnapshot.Capture(doc);
        var info = new RecoveryInfo(FilePath ?? _suggestedPath, DateTime.Now);
        try
        {
            await Task.Run(() =>
            {
                Directory.CreateDirectory(RecoveryDir);
                GopaintFile.SaveToPath(RecoveryFile, snapshot);
                System.IO.File.WriteAllText(RecoveryInfoFile, JsonSerializer.Serialize(info));
            });
            _autosavedToken = token;
            return true;
        }
        catch (Exception ex)
        {
            GD.PushWarning($"Autosave failed: {ex.Message}");
            return false;
        }
    }

    private void DeleteRecovery()
    {
        _autosavedToken = long.MinValue;
        if (!RecoveryEnabled) return;
        try
        {
            if (System.IO.File.Exists(RecoveryFile)) System.IO.File.Delete(RecoveryFile);
            if (System.IO.File.Exists(RecoveryInfoFile)) System.IO.File.Delete(RecoveryInfoFile);
        }
        catch (Exception ex) { GD.PushWarning($"Could not delete the recovery copy: {ex.Message}"); }
    }

    /// <summary>At startup: a leftover recovery copy means the app didn't close normally — offer to restore it.</summary>
    public bool OfferRecovery()
    {
        if (!RecoveryEnabled || !System.IO.File.Exists(RecoveryFile)) return false;
        var info = ReadRecoveryInfo();
        string what = info?.OriginalPath is { } p ? $" to “{Path.GetFileNameWithoutExtension(p)}”" : "";
        string when = info is null ? "" : $" from {info.SavedAt:g}";
        _restore.DialogText = $"Gopaint didn't close normally last time.\nRestore the unsaved changes{what}{when}?";
        _restore.PopupCentered();
        return true;
    }

    private RecoveryInfo? ReadRecoveryInfo()
    {
        try { return System.IO.File.Exists(RecoveryInfoFile) ? JsonSerializer.Deserialize<RecoveryInfo>(System.IO.File.ReadAllText(RecoveryInfoFile)) : null; }
        catch { return null; }
    }

    /// <summary>Opens the recovery copy as an unsaved, untitled document (Save As suggests the original file).</summary>
    public async Task<bool> RestoreRecoveryAsync()
    {
        _restore.Hide();
        var info = ReadRecoveryInfo();
        SetBusy("Restoring…");
        try
        {
            var doc = await Task.Run(() => GopaintFile.LoadFromPath(RecoveryFile));
            OpenNewDocument(doc);
            _suggestedPath = info?.OriginalPath;
            _app.History.MarkUnsaved();
            return true;
        }
        catch (Exception ex) when (ex is GopaintFormatException or IOException)
        {
            ShowError("Couldn't restore", ex.Message);
            DeleteRecovery();
            return false;
        }
        finally
        {
            SetBusy(null);
            UpdateTitle();
        }
    }

    /// <summary>For dev automation: the dialogs a demo needs to show or confirm.</summary>
    internal NewDocumentDialog NewDialog => _new;
    internal ConfirmationDialog UnsavedDialog => _unsaved;
    internal ConfirmationDialog RestoreDialog => _restore;
}
