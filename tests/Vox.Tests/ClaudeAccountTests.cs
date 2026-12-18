using Vox.Core;
using Vox.Core.Claude;

namespace Vox.Tests;

public class ClaudeAccountTests
{
    [Fact]
    public void Each_Vox_account_gets_its_own_folder_and_the_default_keeps_the_CLI_login()
    {
        Assert.Null(ClaudeAccounts.ConfigDir(""));
        Assert.Null(ClaudeAccounts.ConfigDir(null));
        Assert.Equal(Path.Combine(ClaudeAccounts.Root, "account-2"), ClaudeAccounts.ConfigDir("account-2"));
        // No paths from the settings file into other folders.
        Assert.Throws<ArgumentException>(() => ClaudeAccounts.ConfigDir(@"..\..\x"));
        Assert.Throws<ArgumentException>(() => ClaudeAccounts.ConfigDir("C:/x"));
        Assert.False(ClaudeAccounts.Exists(".."));

        var env = new Dictionary<string, string?> { ["CLAUDE_CONFIG_DIR"] = "elders", ["ANTHROPIC_API_KEY"] = "x", ["PATH"] = "p" };
        ClaudeAccounts.Apply(env, "account-2");
        Assert.Equal(Path.Combine(ClaudeAccounts.Root, "account-2"), env["CLAUDE_CONFIG_DIR"]);
        Assert.False(env.ContainsKey("ANTHROPIC_API_KEY"));

        // The default account: no folder of someone else (e.g. a Claude Code session Vox was started from).
        var standard = new Dictionary<string, string?> { ["CLAUDE_CONFIG_DIR"] = "elders", ["PATH"] = "p" };
        ClaudeAccounts.Apply(standard, "");
        Assert.Equal(["PATH"], standard.Keys);
    }

    [Fact]
    public void The_account_list_shows_organisation_plan_and_email()
    {
        var team = ClaudeAccounts.Parse("account-1", """{"loggedIn":true,"authMethod":"claude.ai","orgName":"Voorbeeld BV","subscriptionType":"team","email":"a@b.nl"}""");
        Assert.True(team.LoggedIn);
        Assert.Equal("Voorbeeld BV · Team · a@b.nl", team.Label);

        var personal = ClaudeAccounts.Parse("", """{"loggedIn":true,"authMethod":"claude.ai","orgName":"a@b.nl's Organization","planTier":"pro","email":"a@b.nl"}""");
        Assert.Equal("Persoonlijk · Pro · a@b.nl (standaard)", personal.Label);

        Assert.Equal("Vox-account: niet ingelogd", ClaudeAccounts.Parse("account-3", """{"loggedIn":false}""").Label);
        Assert.Equal("Standaard (login van de Claude-CLI): niet ingelogd", ClaudeAccounts.Parse("", "geen json").Label);
        Assert.True(ClaudeAccounts.Parse("account-1", """{"loggedIn":true,"authMethod":"api_key"}""").ApiKey);
    }

    [Fact]
    public void The_account_is_saved_with_the_settings()
    {
        var s = new VoxSettings { ClaudeAccount = "account-1" };
        Assert.Equal("account-1", s.Clone().ClaudeAccount);
        Assert.Equal("", new VoxSettings().ClaudeAccount);
    }
}
