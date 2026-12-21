using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Vox.Automation;
using Vox.Core;
using Vox.Core.Tools;
using Vox.Gemini;

namespace Vox.Tests;

/// <summary>ConfirmGate is shared (static): tests that set it never run alongside each other.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConfirmGateCollection
{
    public const string Name = "ConfirmGate";
}

[Collection(ConfirmGateCollection.Name)]
public class ConfirmTests : IDisposable
{
    public ConfirmTests() { ConfirmGate.Ask = null; ConfirmGate.Uia = null; ConfirmGate.ResetGrants(); }

    public void Dispose() { ConfirmGate.Ask = null; ConfirmGate.ResetGrants(); }

    private static FocusInfo Focus(string process, int type = UiAutomation.Edit, string name = "", string title = "") => new(process, title, type, name);

    private static KeyCombo Combo(string keys) => KeyParser.ParseCombo(keys, out _)!;

    // ------------------------------------------------------------------ recognising buttons

    [Theory]
    [InlineData("Verzenden", ImportantKind.Send)]
    [InlineData("Send", ImportantKind.Send)]
    [InlineData("Bericht versturen", ImportantKind.Send)]
    [InlineData("Post", ImportantKind.Send)]
    [InlineData("Publiceren", ImportantKind.Send)]
    [InlineData("Opslaan", ImportantKind.Save)]
    [InlineData("Opslaan als…", ImportantKind.Save)]
    [InlineData("Save", ImportantKind.Save)]
    [InlineData("Niet opslaan", ImportantKind.Save)]
    [InlineData("Verwijderen", ImportantKind.Delete)]
    [InlineData("Delete", ImportantKind.Delete)]
    [InlineData("Prullenbak leegmaken", ImportantKind.Delete)]
    [InlineData("Empty Recycle Bin", ImportantKind.Delete)]
    [InlineData("Nu kopen", ImportantKind.Buy)]
    [InlineData("Bestelling plaatsen", ImportantKind.Buy)]
    [InlineData("Place order", ImportantKind.Buy)]
    [InlineData("Betalen", ImportantKind.Buy)]
    [InlineData("Afrekenen", ImportantKind.Buy)]
    public void Important_button_names_are_recognised(string name, ImportantKind kind) =>
        Assert.Equal(kind, ConfirmGate.KindOf(name));

    [Theory]
    [InlineData("Annuleren")]
    [InlineData("OK")]
    [InlineData("Postvak IN")]
    [InlineData("Verzonden items")]
    [InlineData("Opgeslagen")]
    [InlineData("Nieuwe e-mail")]
    [InlineData("Beantwoorden")]
    [InlineData("")]
    [InlineData("Re: kun jij het bestand verwijderen en daarna de nieuwe versie versturen naar het team?")]
    public void Ordinary_names_are_not_important(string name) => Assert.Null(ConfirmGate.KindOf(name));

    [Fact]
    public void Only_buttons_links_and_menu_items_count_not_folders_or_rows()
    {
        Assert.Equal(ImportantKind.Send, ConfirmGate.ForElement(UiAutomation.Button, "Verzenden", "Outlook")?.Kind);
        Assert.Equal(ImportantKind.Delete, ConfirmGate.ForElement(UiAutomation.MenuItem, "Verwijderen", null)?.Kind);
        Assert.Equal(ImportantKind.Save, ConfirmGate.ForElement(UiAutomation.Hyperlink, "Opslaan", null)?.Kind);
        Assert.Null(ConfirmGate.ForElement(UiAutomation.TreeItem, "Verwijderde items", null));
        Assert.Null(ConfirmGate.ForElement(UiAutomation.ListItem, "Verzenden", null));
        Assert.Contains("‘Verzenden’", ConfirmGate.ForElement(UiAutomation.Button, "Verzenden", "Outlook")!.What);
        Assert.Contains("Outlook", ConfirmGate.ForElement(UiAutomation.Button, "Verzenden", "Outlook")!.What);
    }

    // ------------------------------------------------------------------ keys

    [Fact]
    public void Ctrl_s_always_saves()
    {
        Assert.Equal(ImportantKind.Save, ConfirmGate.ForCombo(Combo("ctrl+s"), Focus("photoshop", 0))?.Kind);
        Assert.Equal(ImportantKind.Save, ConfirmGate.ForCombo(Combo("ctrl+shift+s"), Focus("notepad"))?.Kind);
        Assert.Null(ConfirmGate.ForCombo(Combo("ctrl+t"), Focus("chrome")));
        Assert.Null(ConfirmGate.ForCombo(Combo("s"), Focus("notepad")));
    }

    [Fact]
    public void Ctrl_enter_sends_in_mail_browsers_and_chats_but_not_in_word()
    {
        Assert.Equal(ImportantKind.Send, ConfirmGate.ForCombo(Combo("ctrl+enter"), Focus("OUTLOOK"))?.Kind);
        Assert.Equal(ImportantKind.Send, ConfirmGate.ForCombo(Combo("ctrl+enter"), Focus("chrome", title: "Inbox - Gmail"))?.Kind);
        Assert.Equal(ImportantKind.Send, ConfirmGate.ForCombo(Combo("ctrl+enter"), Focus("ms-teams"))?.Kind);
        Assert.Null(ConfirmGate.ForCombo(Combo("ctrl+enter"), Focus("WINWORD", UiAutomation.Document)));
        Assert.Equal(ImportantKind.Send, ConfirmGate.ForCombo(Combo("alt+s"), Focus("olk"))?.Kind);
        Assert.Null(ConfirmGate.ForCombo(Combo("alt+s"), Focus("notepad")));
    }

    [Fact]
    public void Delete_key_only_for_files_and_mails_not_in_text()
    {
        Assert.Equal(ImportantKind.Delete, ConfirmGate.ForCombo(Combo("delete"), Focus("explorer", UiAutomation.ListItem, "rapport.pdf"))?.Kind);
        Assert.Contains("rapport.pdf", ConfirmGate.ForCombo(Combo("shift+delete"), Focus("explorer", UiAutomation.ListItem, "rapport.pdf"))!.What);
        Assert.Equal(ImportantKind.Delete, ConfirmGate.ForCombo(Combo("delete"), Focus("OUTLOOK", UiAutomation.DataItem, "Vergadering"))?.Kind);
        Assert.Null(ConfirmGate.ForCombo(Combo("delete"), Focus("notepad", UiAutomation.Edit)));
        Assert.Null(ConfirmGate.ForCombo(Combo("delete"), Focus("explorer", UiAutomation.Edit)));
        Assert.Null(ConfirmGate.ForCombo(Combo("delete"), Focus("photoshop", 50033)));
    }

    [Fact]
    public void Enter_sends_in_a_chat_and_presses_a_focused_button()
    {
        Assert.Equal(ImportantKind.Send, ConfirmGate.ForEnter(Focus("WhatsApp"))?.Kind);
        Assert.Equal(ImportantKind.Send, ConfirmGate.ForEnter(Focus("msedge", title: "(3) WhatsApp - Microsoft Edge"))?.Kind);
        Assert.Equal(ImportantKind.Send, ConfirmGate.ForEnter(Focus("notepad", UiAutomation.Button, "Verzenden"))?.Kind);
        Assert.Equal(ImportantKind.Save, ConfirmGate.ForEnter(Focus("notepad", UiAutomation.Edit, "Bestandsnaam:", "Opslaan als"))?.Kind);
        Assert.Null(ConfirmGate.ForEnter(Focus("notepad")));
        Assert.Null(ConfirmGate.ForEnter(Focus("chrome", title: "Google - Google Chrome")));
        Assert.Null(ConfirmGate.ForEnter(Focus("WhatsApp", UiAutomation.ListItem, "Jan")));
        Assert.Null(ConfirmGate.ForEnter(FocusInfo.None));
        // Shift+Enter is a new line in a chat, not sending.
        Assert.Null(ConfirmGate.ForCombo(Combo("shift+enter"), Focus("WhatsApp")));
        Assert.Equal(ImportantKind.Send, ConfirmGate.ForCombo(Combo("enter"), Focus("WhatsApp"))?.Kind);
    }

    // ------------------------------------------------------------------ spoken answers

    [Theory]
    [InlineData("Ja.", true)]
    [InlineData(" ja, doe maar", true)]
    [InlineData("Oké", true)]
    [InlineData("Doe maar", true)]
    [InlineData("Bevestig", true)]
    [InlineData("Nee", false)]
    [InlineData("Nee, niet doen.", false)]
    [InlineData("Ja, nee wacht", false)]
    [InlineData("Laat maar", false)]
    [InlineData("Annuleren", false)]
    public void Spoken_yes_and_no(string text, bool yes) => Assert.Equal(yes, ConfirmGate.ParseSpoken(text));

    [Theory]
    [InlineData("")]
    [InlineData("Hmm")]
    [InlineData("ja dat was een leuke vergadering gisteren met het hele team")]
    public void Other_talk_is_no_answer(string text) => Assert.Null(ConfirmGate.ParseSpoken(text));

    [Fact]
    public async Task Broker_takes_the_spoken_answer_but_not_right_after_opening()
    {
        var broker = new ConfirmBroker();
        ConfirmPrompt? shown = null;
        broker.Changed += p => shown ??= p;
        var ask = broker.AskAsync(new ImportantAction(ImportantKind.Send, "klikken op ‘Verzenden’"), voice: true, TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.True(broker.IsPending);
        Assert.Equal("Versturen?", shown?.Title);
        Assert.Null(broker.Heard("ja")); // the end of what the user said before
        await Task.Delay(ConfirmBroker.IgnoreSpeechAfterOpen + TimeSpan.FromMilliseconds(100));
        Assert.Null(broker.Heard(" Ne"));
        Assert.False(broker.Heard("e."));
        Assert.False(await ask);
        Assert.False(broker.IsPending);
    }

    [Fact]
    public async Task Broker_answers_no_on_timeout_and_one_question_at_a_time()
    {
        var broker = new ConfirmBroker();
        var first = broker.AskAsync(new ImportantAction(ImportantKind.Save, "a"), false, TimeSpan.FromMilliseconds(150), CancellationToken.None);
        var second = broker.AskAsync(new ImportantAction(ImportantKind.Delete, "b"), false, TimeSpan.FromSeconds(10), CancellationToken.None);
        Assert.False(await first);
        for (int i = 0; i < 50 && !broker.IsPending; i++) await Task.Delay(10);
        Assert.True(broker.Answer(true));
        Assert.True(await second);
        Assert.False(broker.Answer(true));
    }

    // ------------------------------------------------------------------ asking

    [Fact]
    public async Task A_no_refuses_the_step_and_a_yes_covers_the_apps_own_confirmation()
    {
        var asked = new List<string>();
        bool answer = false;
        ConfirmGate.Ask = (a, _) => { asked.Add(a.What); return Task.FromResult(answer); };

        var denied = await ConfirmGate.ConfirmAsync(new ImportantAction(ImportantKind.Delete, "x verwijderen"), CancellationToken.None);
        Assert.NotNull(denied);
        Assert.False(denied!.Ok);
        Assert.Contains("geweigerd", denied.Message);

        answer = true;
        Assert.Null(await ConfirmGate.ConfirmAsync(new ImportantAction(ImportantKind.Delete, "y verwijderen"), CancellationToken.None));
        // "Weet je zeker...?" → "Verwijderen" right after: no second popup.
        Assert.Null(await ConfirmGate.ConfirmAsync(new ImportantAction(ImportantKind.Delete, "klikken op ‘Verwijderen’"), CancellationToken.None));
        // Another kind still asks.
        Assert.Null(await ConfirmGate.ConfirmAsync(new ImportantAction(ImportantKind.Send, "versturen"), CancellationToken.None));
        Assert.Equal(new[] { "x verwijderen", "y verwijderen", "versturen" }, asked);

        ConfirmGate.ResetGrants();
        Assert.Null(await ConfirmGate.ConfirmAsync(new ImportantAction(ImportantKind.Delete, "z"), CancellationToken.None));
        Assert.Equal(4, asked.Count);
    }

    [Fact]
    public async Task Nothing_is_asked_when_confirming_is_off()
    {
        Assert.Null(await ConfirmGate.ConfirmAsync(new ImportantAction(ImportantKind.Buy, "kopen"), CancellationToken.None));
        Assert.Null(ConfirmGate.EnterIn(new UiElement { Id = 1, ControlType = UiAutomation.Edit, Name = "Bericht", Bounds = default }));
    }

    private static ToolRegistry ConfirmingTool(TimeSpan timeout) => new ToolRegistry().Also(r => r.Add(new ToolDefinition
    {
        Name = "send",
        Description = "test",
        Timeout = timeout,
        RefreshScreen = false,
        Handler = async (_, ct) => await ConfirmGate.ConfirmAsync(new ImportantAction(ImportantKind.Send, "versturen"), ct).ConfigureAwait(false)
                                   ?? ToolResult.Success("verstuurd"),
    }));

    [Fact]
    public async Task The_tool_time_limit_stands_still_while_the_user_decides()
    {
        ConfirmGate.Ask = async (_, ct) => { await Task.Delay(600, ct); return true; };
        using var exec = new ToolExecutor(ConfirmingTool(TimeSpan.FromMilliseconds(200)), () => null);
        var done = new TaskCompletionSource<JsonObject>();
        exec.Enqueue(new FunctionCall("1", "send", new JsonObject()), r => done.TrySetResult(r));
        var response = await done.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True((bool)response["ok"]!, response.ToJsonString());
    }

    [Fact]
    public async Task A_call_cancelled_by_the_server_during_the_popup_still_runs_on_yes_and_is_reported()
    {
        var answer = new TaskCompletionSource<bool>();
        var opened = new TaskCompletionSource();
        ConfirmGate.Ask = (_, _) => { opened.TrySetResult(); return answer.Task; };
        using var exec = new ToolExecutor(ConfirmingTool(TimeSpan.FromSeconds(10)), () => null);
        var responses = new ConcurrentQueue<JsonObject>();
        var detached = new TaskCompletionSource<DetachedResult>();
        exec.Detached += d => detached.TrySetResult(d);

        exec.Enqueue(new FunctionCall("1", "send", new JsonObject()), r => responses.Enqueue(r));
        await opened.Task.WaitAsync(TimeSpan.FromSeconds(5));
        exec.CancelFromServer(["1"]); // the user started talking ("ja")
        answer.SetResult(true);

        var d = await detached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(d.Ok);
        Assert.Equal("verstuurd", d.Message);
        Assert.Empty(responses); // the server no longer expects a response for that call
    }
}

internal static class TestExtensions
{
    public static T Also<T>(this T value, Action<T> act) { act(value); return value; }
}
