using Vox.Core;
using Vox.Core.Setup;

namespace Vox.Tests;

public class SetupChoicesTests
{
    [Theory]
    [InlineData(AiProvider.Gemini, null, false, true)]   // just installed
    [InlineData(AiProvider.Gemini, "key", false, true)]  // key in the environment, but never set up
    [InlineData(AiProvider.Gemini, "key", true, false)]  // an existing user never sees it
    [InlineData(AiProvider.Gemini, "", true, true)]      // the key is gone: Vox cannot work
    [InlineData(AiProvider.Claude, null, true, false)]   // no Gemini key needed
    public void Wizard_comes_only_when_vox_was_not_set_up(AiProvider service, string? key, bool exists, bool needed)
    {
        var s = new VoxSettings { InputProvider = service, ControlProvider = service };
        Assert.Equal(needed, SetupChoices.Needed(s, key, exists));
    }

    [Theory]
    [InlineData(AiProvider.Claude)]
    [InlineData(AiProvider.ChatGpt)]
    public void Another_service_does_everything_without_a_gemini_key(AiProvider service)
    {
        var s = new VoxSettings();
        SetupChoices.UseService(s, service);
        Assert.Equal([service], SetupChoices.Services(s));
        Assert.False(s.NeedsGeminiKey);
    }

    [Fact]
    public void Gemini_alone_needs_no_claude()
    {
        var s = new VoxSettings(); // the default gives background tasks to Claude
        Assert.Equal([AiProvider.Gemini, AiProvider.Claude], SetupChoices.Services(s));
        SetupChoices.UseService(s, AiProvider.Gemini);
        SetupChoices.UseHelper(s, GeminiHelper.None);
        Assert.Equal([AiProvider.Gemini], SetupChoices.Services(s));

        var claude = new VoxSettings { InputProvider = AiProvider.Claude, ControlProvider = AiProvider.Claude };
        SetupChoices.UseService(claude, AiProvider.Gemini);
        Assert.Equal([AiProvider.Gemini], SetupChoices.Services(claude));
    }

    [Theory]
    [InlineData(GeminiHelper.None)]
    [InlineData(GeminiHelper.ClaudeForTasks)]
    [InlineData(GeminiHelper.Claude)]
    [InlineData(GeminiHelper.ChatGpt)]
    public void Helper_choice_reads_back(GeminiHelper helper)
    {
        foreach (var from in Enum.GetValues<GeminiHelper>())
        {
            var s = new VoxSettings();
            SetupChoices.UseHelper(s, from);
            SetupChoices.UseHelper(s, helper);
            Assert.Equal(helper, SetupChoices.HelperOf(s));
        }
    }

    [Fact]
    public void Going_through_again_keeps_a_combination_from_the_settings()
    {
        var s = new VoxSettings { InputProvider = AiProvider.Gemini, ControlProvider = AiProvider.Gemini, ComputerUseModel = "gemini-4-hydrogen" };
        SetupChoices.UseService(s, AiProvider.Gemini);
        SetupChoices.UseHelper(s, SetupChoices.HelperOf(s));
        Assert.Equal("gemini-4-hydrogen", s.ComputerUseModel);

        s = new VoxSettings { InputProvider = AiProvider.ChatGpt, ControlProvider = AiProvider.Claude };
        SetupChoices.UseService(s, AiProvider.ChatGpt);
        Assert.Equal(AiProvider.Claude, s.ControlProvider);
    }

    [Fact]
    public void Claude_does_not_open_the_microphone()
    {
        var s = new VoxSettings { ListeningMode = ListeningMode.On };
        SetupChoices.UseService(s, AiProvider.Claude);
        Assert.Equal(ListeningMode.Off, s.ListeningMode);
    }

    [Theory]
    [InlineData("Ctrl+Space", "Ctrl+Alt+Space", null)]
    [InlineData("F9", "Shift+F10", null)]
    [InlineData("A", "Ctrl+Alt+Space", "nodig")]
    [InlineData("Shift+A", "Ctrl+Alt+Space", "nodig")]
    [InlineData("Ctrl+Space", "ctrl+spatie", "dezelfde")]
    [InlineData("", "Ctrl+Alt+Space", "klopt niet")]
    public void Hotkeys_that_would_block_typing_are_refused(string input, string listen, string? problem)
    {
        var found = SetupChoices.HotkeyProblem(new HotkeySettings { FocusInput = input, Listen = listen });
        if (problem is null) Assert.Null(found);
        else Assert.Contains(problem, found);
    }

    [Fact]
    public void Default_hotkeys_are_fine() => Assert.Null(SetupChoices.HotkeyProblem(new HotkeySettings()));

    [Fact]
    public void Summary_leaves_out_talking_when_only_typing()
    {
        var s = new VoxSettings();
        SetupChoices.UseService(s, AiProvider.Claude);
        var rows = SetupChoices.Summary(s).ToDictionary(r => r.Heading, r => r.Value);
        Assert.StartsWith("Alleen typen", rows["Praten en typen"]);
        Assert.DoesNotContain("praten", rows["Sneltoetsen"]);
    }

    [Fact]
    public void Names_are_joined_like_a_sentence()
    {
        Assert.Equal("Google", SetupChoices.Join(["Google"]));
        Assert.Equal("Google en Anthropic", SetupChoices.Join(["Google", "Anthropic"]));
        Assert.Equal("Google, OpenAI en Anthropic", SetupChoices.Join(["Google", "OpenAI", "Anthropic"]));
    }
}
