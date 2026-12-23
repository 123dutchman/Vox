using System.Diagnostics;
using Vox.Core;
using Vox.Core.ChatGpt;
using Vox.Core.Claude;
using Vox.Core.Setup;

namespace Vox.App;

/// <summary>ChatGPT's sign-in, and whether the model Vox will use understands speech.</summary>
public sealed record ChatGptState(bool SignedIn, bool HearsSpeech);

/// <summary>
/// Everything the setup wizard does outside its window: looking for the CLIs, signing in, testing and saving. Apart from
/// the window, so the wizard can be tried with made-up answers.
/// </summary>
public class SetupBackend
{
    public virtual string? GeminiKey => VoxSettings.LoadApiKey();
    public virtual bool GeminiKeyFromEnvironment => VoxSettings.ApiKeyFromEnvironment;
    public virtual bool HasClaudeKey => !string.IsNullOrEmpty(VoxSettings.LoadClaudeKey()) || VoxSettings.ClaudeKeyFromEnvironment;
    public virtual bool HasDutchVoice => Vox.Audio.WindowsSpeech.FindVoice("nl") is not null;
    public virtual bool AutostartOn => Autostart.IsOn;

    public virtual Vox.Audio.IMicCapture OpenMicrophone() => new Vox.Audio.WasapiMicCapture();

    public virtual bool IsInstalled(AiProvider service) => service switch
    {
        AiProvider.Claude => ClaudeCli.FindClaude() is not null,
        AiProvider.ChatGpt => CodexAppServer.FindCodex() is not null,
        _ => true,
    };

    /// <summary>
    /// Runs the official install command in a PowerShell window the user can follow; completes when that window closes.
    /// </summary>
    public virtual async Task InstallAsync(AiProvider service)
    {
        var command = SetupChoices.InstallCommand(service) ?? throw new InvalidOperationException("Hiervoor hoeft niets geïnstalleerd te worden.");
        var psi = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = false };
        foreach (var a in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", command + "; Write-Host ''; Read-Host 'Klaar. Druk op Enter om terug te gaan naar Vox'" })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("PowerShell startte niet.");
        await p.WaitForExitAsync();
    }

    public virtual async Task<IReadOnlyList<ClaudeAccountStatus>> ClaudeAccountsAsync() =>
        await Task.WhenAll(ClaudeAccounts.List().Select(id => Task.Run(() => ClaudeAccounts.StatusAsync(id))));

    /// <summary>Signs in with a new Vox account (its own login); null when the user did not finish.</summary>
    public virtual async Task<ClaudeAccountStatus?> AddClaudeAccountAsync()
    {
        var id = ClaudeAccounts.Create();
        ClaudeAccountStatus? status = null;
        try
        {
            await ClaudeAccounts.LoginAsync(id);
            status = await Task.Run(() => ClaudeAccounts.StatusAsync(id));
            return status.LoggedIn ? status : null;
        }
        finally
        {
            if (status?.LoggedIn != true)
                try { await ClaudeAccounts.RemoveAsync(id); } catch { /* an empty folder stays behind */ }
        }
    }

    public virtual async Task<ChatGptState> ChatGptAsync(string wantedModel)
    {
        var server = CodexAppServer.Shared;
        if (!await Task.Run(() => server.IsSignedInAsync())) return new ChatGptState(false, true);
        var models = await Task.Run(() => server.ModelsAsync());
        var model = models.FirstOrDefault(m => m.Id == wantedModel) ?? models.FirstOrDefault();
        return new ChatGptState(true, model?.Audio == true);
    }

    public virtual Task SignInChatGptAsync() =>
        Task.Run(() => CodexAppServer.Shared.SignInAsync(url => OpenPage(url.ToString()), CancellationToken.None));

    /// <summary>Connects once with this key; null when it works.</summary>
    public virtual Task<string?> TestGeminiAsync(VoxSettings settings, string key) => VoxSession.TestConnectionAsync(settings, key);

    /// <summary>Checks the key and the model without spending tokens; null when it works.</summary>
    public virtual async Task<string?> TestClaudeKeyAsync(VoxSettings settings, string? key)
    {
        try
        {
            await Task.Run(() => ClaudeChat.CheckAsync(ClaudeChat.CreateClient(key ?? VoxSettings.LoadClaudeKey()), settings.ClaudeModel, CancellationToken.None));
            return null;
        }
        catch (Exception ex) { return ClaudeErrors.Describe(ex); }
    }

    public virtual void OpenPage(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    /// <summary>Saves newly typed keys (encrypted) and starting with Windows; returns what went wrong, or null.</summary>
    public virtual string? Save(string? newGeminiKey, string? newClaudeKey, bool autostart)
    {
        if (!string.IsNullOrWhiteSpace(newGeminiKey) && !GeminiKeyFromEnvironment) VoxSettings.SaveApiKey(newGeminiKey);
        if (!string.IsNullOrWhiteSpace(newClaudeKey)) VoxSettings.SaveClaudeKey(newClaudeKey);
        return Autostart.Set(autostart);
    }
}
