using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Godot;

namespace Gopaint.App.Files;

/// <summary>
/// "Set up ffmpeg": says why ffmpeg is needed and offers to install it with winget (Windows' package manager:
/// <c>winget install Gyan.FFmpeg</c>, which <see cref="FfmpegRunner.Find"/> then finds in winget's folders without a
/// restart) or to locate an ffmpeg executable. ffmpeg isn't bundled (size, GPL builds); see the decision record.
/// Raises <see cref="Found"/> once ffmpeg is usable.
/// </summary>
public partial class FfmpegSetupDialog : AcceptDialog
{
    public const string WingetPackage = "Gyan.FFmpeg";

    private Label _text = null!, _status = null!;
    private Button _install = null!, _locate = null!;
    private FileDialog _locateDialog = null!;
    private bool _installing;

    /// <summary>ffmpeg can be used now: installed or located (the path).</summary>
    public event Action<string>? Found;

    public override void _Ready()
    {
        Title = "Set up ffmpeg";
        OkButtonText = "Close";
        var box = new VBoxContainer { CustomMinimumSize = new Vector2(440, 0) };
        box.AddThemeConstantOverride("separation", 10);
        _text = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(440, 0) };
        box.AddChild(_text);
        var buttons = new HBoxContainer();
        _install = new Button { Text = "Install with winget", TooltipText = $"Runs: winget install --id {WingetPackage} (downloads about 100 MB and accepts its licence)" };
        _install.Pressed += () => _ = InstallAsync();
        buttons.AddChild(_install);
        _locate = new Button { Text = "Locate ffmpeg…" };
        _locate.Pressed += () => _locateDialog.PopupCentered();
        buttons.AddChild(_locate);
        box.AddChild(buttons);
        _status = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, CustomMinimumSize = new Vector2(440, 0), Modulate = new Color(0.8f, 0.8f, 0.85f) };
        box.AddChild(_status);
        AddChild(box);

        _locateDialog = new FileDialog
        {
            FileMode = FileDialog.FileModeEnum.OpenFile, Access = FileDialog.AccessEnum.Filesystem, UseNativeDialog = true,
            Title = "Locate ffmpeg", Filters = new[] { OperatingSystem.IsWindows() ? "ffmpeg.exe ; ffmpeg" : "ffmpeg ; ffmpeg" },
            Size = new Vector2I(820, 560),
        };
        _locateDialog.FileSelected += p =>
        {
            AppState.Instance.Settings.FfmpegPath = p;
            AppState.Instance.Settings.Save();
            Succeed(p, "Using " + p);
        };
        AddChild(_locateDialog);
    }

    /// <summary>Shows the dialog; <paramref name="reason"/> says what needs ffmpeg.</summary>
    public void Open(string reason)
    {
        string? current = FfmpegRunner.Find(AppState.Instance.Settings.FfmpegPath);
        _text.Text = reason + (current is null ? "" : $"\n\nCurrently using: {current}");
        bool winget = FindWinget() is not null;
        _install.Visible = winget;
        _install.Disabled = _installing;
        _status.Text = _installing ? "Installing…" : winget ? "" : "winget isn't available: install ffmpeg yourself (ffmpeg.org) and locate ffmpeg.exe.";
        ResetSize();
        PopupCentered(new Vector2I(480, 0));
    }

    private void Succeed(string ffmpeg, string message)
    {
        _status.Text = message;
        Found?.Invoke(ffmpeg);
    }

    private async Task InstallAsync()
    {
        if (_installing || FindWinget() is not { } winget) return;
        _installing = true;
        _install.Disabled = true;
        _status.Text = "Installing ffmpeg with winget… (a large download; this can take a few minutes)";
        GetOkButton().Text = "Hide";
        var (exit, tail) = await Task.Run(() => RunWinget(winget));
        _installing = false;
        _install.Disabled = false;
        GetOkButton().Text = "Close";
        if (FfmpegRunner.Find(AppState.Instance.Settings.FfmpegPath) is { } found) Succeed(found, $"Installed: {found}");
        else _status.Text = $"winget couldn't install ffmpeg (exit code {exit}).\n{tail}".TrimEnd();
    }

    private static (int Exit, string Tail) RunWinget(string winget)
    {
        var psi = new ProcessStartInfo(winget)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in new[] { "install", "--id", WingetPackage, "--exact", "--silent", "--accept-source-agreements", "--accept-package-agreements" })
            psi.ArgumentList.Add(a);
        var lines = new Queue<string>();
        void Keep(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            line = line.Split('\r')[^1].Trim(); // progress bars redraw with \r
            if (line.Length == 0) return;
            lock (lines)
            {
                lines.Enqueue(line);
                while (lines.Count > 6) lines.Dequeue();
            }
        }
        try
        {
            using var p = Process.Start(psi)!;
            p.OutputDataReceived += (_, e) => Keep(e.Data);
            p.ErrorDataReceived += (_, e) => Keep(e.Data);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            p.WaitForExit();
            lock (lines) return (p.ExitCode, string.Join("\n", lines));
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (-1, ex.Message);
        }
    }

    /// <summary>winget's executable (an app execution alias in WindowsApps), or null (not Windows / not installed).</summary>
    public static string? FindWinget()
    {
        if (!OperatingSystem.IsWindows()) return null;
        string alias = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe");
        if (File.Exists(alias)) return alias;
        foreach (var dir in (System.Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim('"'), "winget.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { /* malformed PATH entry */ }
        }
        return null;
    }
}
