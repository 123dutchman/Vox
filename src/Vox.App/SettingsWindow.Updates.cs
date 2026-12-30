using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Vox.Core;

namespace Vox.App;

/// <summary>The Updates page: which version this is, whether there is a newer one, and updating to it.</summary>
public partial class SettingsWindow
{
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{6F1C2B7A-4D3E-4F5A-9B8C-0A1D2E3F4B5C}_is1"; // AppId in installer\Vox.iss

    private readonly CancellationTokenSource _updateClosed = new();
    private VoxUpdates _updates = new();
    private VoxRelease? _release;
    private CancellationTokenSource? _downloading;
    private bool _updateAsked;

    /// <summary>The user chose to update: the checked installer to start once Vox closes. Nothing else of this window is saved.</summary>
    public (string File, VoxRelease Release, bool Quiet)? Update { get; private set; }

    /// <summary>This Vox was put here by the installer, so the installer can replace it in place.</summary>
    private static bool IsInstalled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
            return key?.GetValue("InstallLocation") is string { Length: > 0 } dir && Environment.ProcessPath is { } exe
                && string.Equals(Path.GetFullPath(dir).TrimEnd('\\'), Path.GetDirectoryName(exe), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException) { return false; }
    }

    private bool _installed = IsInstalled();

    private void SetUpUpdates()
    {
        VersionText.Text = $"Je gebruikt Vox {VoxUpdates.Current}";
        CheckUpdateButton.Click += async (_, _) => await CheckUpdateAsync();
        UpdateButton.Click += async (_, _) => await UpdateAsync();
        UpdateCancelButton.Click += (_, _) => _downloading?.Cancel();
        Tabs.SelectionChanged += async (_, e) =>
        {
            if (e.Source != Tabs || Tabs.SelectedItem != UpdatesTab || _updateAsked) return;
            await CheckUpdateAsync();
        };
        Closed += (_, _) => { _updateClosed.Cancel(); _updates.Dispose(); };
    }

    private async Task CheckUpdateAsync()
    {
        _updateAsked = true;
        CheckUpdateButton.IsEnabled = false;
        UpdateStatus.Text = "Bezig met controleren…";
        try
        {
            var latest = await _updates.LatestAsync(_updateClosed.Token);
            _release = latest.Version > VoxUpdates.Current ? latest : null;
            UpdateStatus.Text = _release is null ? $"Dit is de nieuwste versie. Gecontroleerd om {DateTime.Now:HH:mm}." : $"Vox {latest.Version} is beschikbaar.";
            ShowRelease();
        }
        catch (OperationCanceledException) { /* the window closed */ }
        catch (VoxUpdateException ex) { UpdateStatus.Text = ex.Message; }
        catch (Exception ex)
        {
            VoxLog.Write("Controleren op updates mislukt: " + ex);
            UpdateStatus.Text = "Controleren mislukt: " + ex.Message;
        }
        finally { CheckUpdateButton.IsEnabled = true; }
    }

    private void ShowRelease()
    {
        UpdateCard.Visibility = _release is null ? Visibility.Collapsed : Visibility.Visible;
        if (_release is not { } r) return;
        UpdateTitle.Text = $"Nieuw in Vox {r.Version}";
        UpdateDetails.Text = (r.PublishedUtc is { } at ? $"Uitgebracht op {at.ToLocalTime().ToString("d MMMM yyyy", System.Globalization.CultureInfo.GetCultureInfo("nl-NL"))}, " : "") + $"{r.Size / 1024.0 / 1024.0:0} MB.";
        UpdateNotes.Child = r.Notes.Length > 0 ? MarkdownView.Build(r.Notes, null, 14) : null;
        UpdateHint.Text = _installed
            ? "Vox sluit, wordt bijgewerkt en start vanzelf weer. Je instellingen, gesprekken en plannen blijven bewaard. Wijzigingen die je in dit venster nog niet hebt opgeslagen, vervallen."
            : "Deze Vox is niet met de installer geplaatst en kan zichzelf daarom niet vervangen. De installer zet de nieuwe versie bij je programma's; open Vox daarna via het startmenu. Je instellingen, gesprekken en plannen blijven bewaard.";
        UpdateButtonText.Text = _installed ? "Nu bijwerken" : "Installer downloaden en starten";
    }

    private async Task UpdateAsync()
    {
        if (_release is not { } release || _downloading is not null) return;
        using var cancel = _downloading = CancellationTokenSource.CreateLinkedTokenSource(_updateClosed.Token);
        UpdateButton.IsEnabled = CheckUpdateButton.IsEnabled = false;
        UpdateError.Visibility = Visibility.Collapsed;
        UpdateProgressPanel.Visibility = Visibility.Visible;
        var progress = new Progress<double>(p =>
        {
            UpdateProgress.Value = p * 100;
            UpdateProgressText.Text = p >= 1 ? "Bestand controleren…" : $"Downloaden… {p * 100:0}%";
        });
        UpdateProgress.Value = 0;
        UpdateProgressText.Text = "Downloaden…";
        try
        {
            var file = await _updates.DownloadAsync(release, progress, cancel.Token);
            VoxLog.Write($"Update {release.Version} gedownload en gecontroleerd");
            Update = (file, release, _installed);
            DialogResult = false;
        }
        catch (OperationCanceledException) { /* cancelled, or the window closed */ }
        catch (Exception ex)
        {
            VoxLog.Write("Update downloaden mislukt: " + ex);
            UpdateError.Text = ex is VoxUpdateException ? ex.Message : "Bijwerken mislukt: " + ex.Message;
            UpdateError.Visibility = Visibility.Visible;
        }
        finally
        {
            _downloading = null;
            UpdateProgressPanel.Visibility = Visibility.Collapsed;
            UpdateButton.IsEnabled = CheckUpdateButton.IsEnabled = true;
        }
    }
}
