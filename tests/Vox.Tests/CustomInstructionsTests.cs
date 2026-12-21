using Vox.Core;

namespace Vox.Tests;

public class CustomInstructionsTests
{
    private const string Mine = "Open Azure-gerelateerde websites altijd in Edge.\nOpen WhatsApp, YouTube en Google Maps altijd in Google Chrome.";

    [Fact]
    public void Without_own_instructions_nothing_is_added()
    {
        var s = new VoxSettings { CustomInstructions = "   " };
        Assert.Equal("", VoxSession.CustomGuide(s));
        Assert.DoesNotContain("EIGEN INSTRUCTIES", VoxSession.BuildConfig(s, new Vox.Core.Tools.ToolRegistry(), null, false).SystemInstruction);
    }

    [Fact]
    public void Own_instructions_come_last_for_the_conversation_model()
    {
        var s = new VoxSettings { CustomInstructions = Mine };
        var system = VoxSession.BuildConfig(s, new Vox.Core.Tools.ToolRegistry(), null, false).SystemInstruction!;
        Assert.EndsWith(Mine, system);
        Assert.Contains("open_url en select_tab", system);
        Assert.Contains("veiligheidsregels blijven gelden", system);
    }

    [Fact]
    public void The_background_task_model_gets_them_too()
    {
        var s = new VoxSettings { CustomInstructions = Mine };
        Assert.Contains("altijd in Google Chrome", VoxSession.AgentInstructions(s));
    }

    [Fact]
    public void Very_long_instructions_are_cut()
    {
        var s = new VoxSettings { CustomInstructions = new string('a', VoxSession.MaxCustomInstructions + 500) };
        Assert.True(VoxSession.CustomGuide(s).Length < VoxSession.MaxCustomInstructions + 1000);
    }
}
