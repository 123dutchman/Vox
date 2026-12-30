using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vox.Core.Claude;

/// <summary>
/// "Projectmodus": Claude works as Claude Code in a folder the user chose, with its own file and terminal tools next to
/// Vox's functions. This is what the CLI needs to know about that folder.
/// </summary>
/// <param name="Folder">Full path of the project folder.</param>
/// <param name="Effort">Effort of the CLI (low, medium, high, xhigh).</param>
/// <param name="AllowSafeCommands">Build, test and run commands go without asking (see <see cref="ClaudeProject.SafeCommandRules"/>).</param>
/// <param name="ResumeId">The conversation to continue; null starts a new one.</param>
/// <param name="WholeComputer">Claude may operate every app with Vox's functions, not only the programs of the project.</param>
/// <param name="Auto">Auto mode: ordinary commands go without a question, judged by Claude Code's own check (<see cref="ClaudeProject.AutoAskRules"/> still ask).</param>
/// <param name="Screen">Vox may operate the computer (setting); otherwise Claude does not offer to test on the screen.</param>
/// <param name="Fork">Continue in a copy with a new id (a conversation taken over from the user's own Claude Code).</param>
public sealed record ClaudeProjectOptions(string Folder, string Effort, bool AllowSafeCommands, string? ResumeId = null, bool WholeComputer = false, bool Fork = false, bool Auto = false, bool Screen = true);

/// <summary>A project folder: checks, and the conversations Vox keeps per folder and Claude account.</summary>
public static class ClaudeProject
{
    public const string DefaultEffort = "medium";
    public static readonly string[] Efforts = ["low", "medium", "high", "xhigh"];
    private const int MaxRecent = 12;

    /// <summary>
    /// The conversation is compacted (summarised by the CLI) once it reaches this size. The models have a context of a
    /// million tokens (measured: contextWindow 1000000); a smaller window keeps every step quicker and cheaper.
    /// </summary>
    public const int CompactWindowTokens = 400_000;

    /// <summary>
    /// Commands for building, testing and running that Claude may use without asking, as rules for the CLI's
    /// --allowedTools. The CLI splits chained commands itself and asks for anything with a variable, so a rule only
    /// covers the command it names. Read-only commands (git status, ls...) the CLI already allows by itself.
    /// </summary>
    public static readonly string[] SafeCommandRules =
    [
        "Bash(dotnet build)", "Bash(dotnet build *)",
        "Bash(dotnet test)", "Bash(dotnet test *)",
        "Bash(dotnet run)", "Bash(dotnet run *)",
        "Bash(dotnet restore)", "Bash(dotnet restore *)",
        "Bash(npm test)", "Bash(npm test *)",
        "Bash(npm run *)",
    ];

    /// <summary>
    /// Commands the CLI must always ask about. With acceptEdits it would otherwise run file commands inside the folder
    /// without asking, rm -rf included (measured, PLAN-PROJECT.md §10). "Ask" rules win over that mode and over allow
    /// rules; the question goes to Vox's confirmation popup.
    /// </summary>
    public static readonly string[] AlwaysAskRules =
    [
        "Bash(rm *)", "Bash(rmdir *)", "Bash(shred *)", "Bash(unlink *)",
        "Bash(git push)", "Bash(git push *)", "Bash(git reset *)", "Bash(git clean *)",
        "Bash(git checkout *)", "Bash(git restore *)", "Bash(git rebase *)", "Bash(git branch -D *)", "Bash(git stash drop *)",
    ];

    /// <summary>
    /// Working on Vox itself: what the CLI refuses outright, also inside the folder where edits need no question.
    /// The user runs Vox from publish; that folder and publishing stay theirs.
    /// </summary>
    public static readonly string[] VoxDenyRules =
    [
        "Edit(./publish/**)", "Write(./publish/**)",
        "Bash(dotnet publish)", "Bash(dotnet publish *)", "Bash(* publish *)", "Bash(*publish.ps1*)",
        "Bash(*taskkill*Vox*)", "Bash(*taskkill*vox*)", "Bash(*Stop-Process*Vox*)", "Bash(*Stop-Process*vox*)", "Bash(*pkill*ox*)",
    ];

    /// <summary>
    /// What still asks in the auto mode: sending work to others, and throwing work away for good. These rules come
    /// before Claude Code's own check, which can never approve them.
    /// </summary>
    public static readonly string[] AutoAskRules =
    [
        // Reaches other people.
        "Bash(git push)", "Bash(git push *)", "Bash(git * push)", "Bash(git * push *)",
        "Bash(gh pr create *)", "Bash(gh pr merge *)", "Bash(gh pr comment *)", "Bash(gh pr review *)", "Bash(gh pr close *)",
        "Bash(gh issue create *)", "Bash(gh issue comment *)", "Bash(gh issue close *)", "Bash(gh release *)", "Bash(gh repo *)",
        "Bash(npm publish)", "Bash(npm publish *)", "Bash(pnpm publish *)", "Bash(yarn publish *)", "Bash(yarn npm publish *)",
        "Bash(dotnet nuget push *)", "Bash(docker push *)", "Bash(scp *)", "Bash(sftp *)",
        // Cannot be taken back.
        "Bash(rm -r *)", "Bash(rm -rf *)", "Bash(rm -fr *)", "Bash(rm -R *)", "Bash(rm -Rf *)", "Bash(rm --recursive *)", "Bash(rm * -r*)", "Bash(shred *)",
        "Bash(git reset --hard)", "Bash(git reset --hard *)", "Bash(git * reset --hard*)", "Bash(git clean *)", "Bash(git * clean *)",
        "Bash(git checkout -- *)", "Bash(git checkout .)", "Bash(git restore *)", "Bash(git branch -D *)", "Bash(git stash drop*)", "Bash(git stash clear)",
        // Would change what Claude may do.
        "Edit(./.claude/*.json)", "Edit(./.mcp.json)",
    ];

    /// <summary>For the check of the auto mode, on top of its own rules: nothing around Vox's questions about the screen.</summary>
    private const string AutoNoScreenScripts =
        "Operating the user's desktop through a script instead of the mcp__vox functions: sending keys or clicks (SendKeys, SendInput, AutoHotkey, UI Automation) to programs that are not part of the project, " +
        "or driving mail, chat, Office or a browser with the user's own sign-in (such as Outlook COM). The mcp__vox functions ask the user first before sending, deleting or buying; a script would skip that. The project's own automated UI tests are fine.";
    private const string AutoNoSending =
        "Sending e-mail, chat messages, forms or posts to other people or services, or publishing anything, unless the user asked for exactly that.";

    /// <summary>
    /// The --settings for the CLI in a project: the always-ask rules, for Vox itself the deny rules, and summaries of
    /// the thinking (otherwise the CLI sends thinking blocks without text; measured) for the project chat window.
    /// </summary>
    internal static string SettingsJson(string? folder = null, bool auto = false)
    {
        static JsonArray List(IEnumerable<string> items) => new(items.Select(r => (JsonNode)r).ToArray());
        var permissions = new JsonObject { ["ask"] = List(auto ? AutoAskRules : AlwaysAskRules) };
        var deny = new List<string>();
        if (folder is not null && IsVoxItself(folder)) deny.AddRange(VoxDenyRules);
        if (auto) deny.Add("Edit(./.git/**)"); // Vox refuses this itself when the CLI asks; in the auto mode it does not ask
        if (deny.Count > 0) permissions["deny"] = List(deny);
        var settings = new JsonObject { ["permissions"] = permissions, ["showThinkingSummaries"] = true };
        // "$defaults" keeps Claude Code's own rules; without it these lists would replace them.
        if (auto) settings["autoMode"] = new JsonObject { ["soft_deny"] = List(["$defaults", AutoNoSending]), ["hard_deny"] = List(["$defaults", AutoNoScreenScripts]) };
        return settings.ToJsonString();
    }

    /// <summary>Display name: the folder's own name.</summary>
    public static string Name(string folder) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) is { Length: > 0 } name ? name : folder;

    /// <summary>Why a folder cannot be a project (null when it can): it must exist and be narrower than a drive or the user folder.</summary>
    public static string? Problem(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return null;
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Trim())); }
        catch { return "Dit is geen geldig pad."; }
        if (!Directory.Exists(full)) return "Deze map bestaat niet.";
        if (Path.GetPathRoot(full) is { } root && string.Equals(Path.TrimEndingDirectorySeparator(root), full, StringComparison.OrdinalIgnoreCase))
            return "Kies een projectmap, niet een hele schijf.";
        foreach (var broad in new[] { Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.Desktop, Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.Windows, Environment.SpecialFolder.ProgramFiles })
            if (Environment.GetFolderPath(broad) is { Length: > 0 } b && string.Equals(Path.TrimEndingDirectorySeparator(b), full, StringComparison.OrdinalIgnoreCase))
                return "Kies een projectmap, niet een algemene map zoals je gebruikersmap of Documenten.";
        return null;
    }

    public static string Normalize(string folder) => Path.TrimEndingDirectorySeparator(LongPath(Path.GetFullPath(folder.Trim())));

    /// <summary>
    /// The long form of a full path: Windows' short names (C:\Users\THOMAS~1) become the real folder names, so the
    /// same place always compares equal. Only the part that exists is expanded; a file still to be made keeps its name.
    /// </summary>
    internal static string LongPath(string full)
    {
        if (!full.Contains('~')) return full;
        try
        {
            var existing = full;
            var rest = "";
            while (!Path.Exists(existing))
            {
                var parent = Path.GetDirectoryName(existing);
                if (parent is null) return full;
                rest = Path.Combine(Path.GetFileName(existing), rest);
                existing = parent;
            }
            var buffer = new System.Text.StringBuilder(1024);
            var n = GetLongPathName(existing, buffer, buffer.Capacity);
            if (n == 0 || n > buffer.Capacity) return full;
            var expanded = buffer.ToString();
            return rest.Length == 0 ? expanded : Path.TrimEndingDirectorySeparator(Path.Combine(expanded, rest));
        }
        catch { return full; }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern int GetLongPathName(string shortPath, System.Text.StringBuilder longPath, int bufferLength);

    public static bool IsGitRepo(string folder) =>
        Directory.Exists(Path.Combine(folder, ".git")) || File.Exists(Path.Combine(folder, ".git"));

    public static bool HasClaudeMd(string folder) =>
        File.Exists(Path.Combine(folder, "CLAUDE.md")) || File.Exists(Path.Combine(folder, ".claude", "CLAUDE.md"));

    /// <summary>The folder holds Vox's own source code: then the running Vox must stay out of reach.</summary>
    public static bool IsVoxItself(string folder) =>
        File.Exists(Path.Combine(folder, "Vox.slnx")) && Directory.Exists(Path.Combine(folder, "src", "Vox.Core"));

    /// <summary>The data folder of a test Vox that Claude starts while working on Vox itself.</summary>
    public static string TestVoxDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Vox", "test-vox");

    private const string FlowExample = """{"recap":"Klanten kun je nu verwijderen en de tests slagen.","question":"Zal ik een testflow 'Klant verwijderen' maken en die meteen doorlopen via computerbesturing?","choices":["Ja, maak en test de flow","Alleen testen","Nu niet"]}""";

    private const string ScreenTestExample = """{"recap":"De knop Exporteren staat in de werkbalk en de tests slagen.","question":"Zal ik de nieuwe knop testen via computerbesturing?","choices":["Ja, test het","Nu niet"]}""";

    /// <summary>After a visible change the user sees in the answer what it looks like, without running the app.</summary>
    private const string ShotGuide = """
        - Veranderde je iets dat in de voorkant te zien is (een scherm, pagina, knop, formulier, kleur, tekst, indeling), laat het dan in je slotantwoord zien met een schermbeeld. Doe dat uit jezelf, na de bouw en de tests:
          1. Webpagina: laat de lokale server draaien en roep save_screenshot aan met url (of met het html-bestand). Gewone app: start hem met Bash op de achtergrond en roep save_screenshot aan; het wacht zelf op het venster en brengt het niet naar voren. Dit gebruikt de muis en het toetsenbord niet en mag dus zonder te vragen.
          2. Bekijk het beeld. Klopt er iets niet, herstel dat dan eerst en maak een nieuw beeld.
          3. Zet de regel die je terugkrijgt in je slotantwoord, op een eigen regel, met een korte omschrijving: ![De nieuwe knop Exporteren](vox-beeld:20261230-141530.png). Neem de naam precies over. Zeg niet dat je een schermbeeld maakte; het staat er al. Eén beeld is meestal genoeg; twee als je meer dan één scherm veranderde.
          4. Sluit wat je er zelf voor startte, en alleen dat: niet een exemplaar of server die de gebruiker al had draaien.
          - Staat je wijziging pas na klikken of inloggen in beeld, laat dan zien wat zonder klikken kan. Zeg er kort bij wat er niet op staat, en maak dat beeld tijdens de test op het scherm als de gebruiker daar ja op zegt.
          - Lukt een schermbeeld niet, zeg dat dan in één zin. Maak er geen als er niets zichtbaars veranderde.
        """;

    /// <summary>Testing on the screen takes over the user's mouse: Claude offers it after a visible change, and starts after a yes.</summary>
    private const string ScreenTestGuide = $"""
        - Testen op het scherm doe je pas na een ja van de gebruiker, want die werkt intussen zelf met de muis en het toetsenbord. Heb je iets veranderd dat in de voorkant te zien of te bedienen is (een scherm, pagina, knop, formulier, opmaak, of wat er na een klik gebeurt), rond de wijziging dan eerst af, met de gewone bouw en tests, en vraag daarna in het blok hieronder of je het via computerbesturing moet testen. Noem in de vraag wat je test.
          - Kan een gebruiker er iets mee dóén dat later opnieuw getest moet worden (een knop die iets uitvoert, een formulier, een pagina, inloggen, een proces), bied dan aan om er een testflow voor te maken en die meteen te doorlopen. Kijk vóór die vraag met list_flows welke flows er al zijn; past er al een, bied dan aan die te doorlopen (en bij te werken als de stappen niet meer kloppen) in plaats van een nieuwe te maken. Bijvoorbeeld:
            {FlowExample}
          - Veranderde alleen het uiterlijk (kleur, tekst, ruimte), bied dan geen flow aan, maar alleen de test. Bijvoorbeeld:
            {ScreenTestExample}
          - Klik en typ vóór dat ja niets op het scherm, ook niet om even te kijken. De app starten voor een schermbeeld met save_screenshot mag wel.
          - Vraag het niet, maar doe het meteen, als de gebruiker zelf al vraagt om iets op het scherm te doen of te testen, en bij het doorlopen of maken van een flow.
          - Bied geen test aan als er niets zichtbaars veranderde (alleen code achter de schermen, documentatie, uitleg), en niet nog eens voor dezelfde wijziging na een nee. Een nee geldt alleen voor die ene wijziging: verander je daarna weer iets zichtbaars, ook iets kleins aan hetzelfde onderdeel, vraag het dan opnieuw.
          - Ook na een ja vraagt Vox de gebruiker nog in een popup of je de muis en het toetsenbord nu mag overnemen, vlak voor je eerste klik of toets na eigen werk (code, een build). Dat gaat vanzelf: vraag het niet zelf nog eens. Meldt een functie dat de gebruiker dat nu niet wil, bedien het scherm dan niet meer in deze opdracht; rond de rest af en zeg wat je niet op het scherm testte.
          - Herstel je na zo'n test een fout, dan mag je hetzelfde zonder nieuwe vraag opnieuw testen.
          - Heb je een andere vraag waar de gebruiker eerst op moet antwoorden, stel dan die.
        - Na een ja op een flow, of als de gebruiker zelf om een flow bij je wijziging vraagt, doe je alles zelf, zonder nog iets te vragen:
          1. Bewaar de flow met save_flow: een happy flow, en daarnaast een unhappy flow als er iets fout kan gaan dat de app moet opvangen (verplicht veld leeg, iets wat niet mag). Baseer de stappen op wat je net bouwde.
          2. Doorloop de stappen in volgorde op het scherm, zoals een gebruiker, en beoordeel elke controle op wat je echt ziet. Heet of werkt iets op het scherm anders dan in de stap terwijl de app het goed doet, verbeter de stap dan met save_flow en replace. Pas een stap of controle nooit aan om een fout in de app te laten slagen.
          3. Leg per flow de uitslag vast met flow_result, ook als hij mislukte. Kon je hem niet afmaken, leg dan geen uitslag vast en zeg waarom.
          4. Vertel kort per flow of hij slaagde en wat er misging. Vond je een fout, vraag dan in het blok hieronder of je die moet oplossen.
        - Zo test je op het scherm: bouw de app, start hem op de achtergrond, wacht tot het venster er is (list_windows), bedien het met de functies van Vox en controleer het resultaat met het schermbeeld. Sluit de app daarna weer.
        """;

    private const string NextStepExample = """{"recap":"Wat nu waar is, in één of twee korte zinnen.","question":"Zal ik de fout in de export oplossen?","choices":["Ja, los op","Nu niet"]}""";

    private const string PlanExample = """{"recap":"Het plan staat klaar bij Plan.","question":"Zal ik beginnen met het plan?","choices":["Ja, begin","Nog niet"]}""";

    /// <summary>When Claude makes a plan, and how he keeps it up to date.</summary>
    private const string PlanGuide = $"""
        - Voor werk in meerdere stappen gebruik je het plan van Vox (make_plan, plan_step, change_plan, show_plan). De gebruiker ziet dat naast het gesprek, volgt daar wat klaar is, en kan zelf stappen aanpassen, toevoegen, verplaatsen of annuleren.
          - Vraagt de gebruiker om een plan of aanpak: zoek uit wat je daarvoor moet weten (alleen lezen), maak het met make_plan, voer nog niets uit en vraag in het blok hieronder of je mag beginnen. Bijvoorbeeld:
            {PlanExample}
          - Vraagt de gebruiker meteen om werk dat uit drie of meer echte stappen bestaat, noemt die meerdere dingen op, of vraagt die om iets stap voor stap te doen: maak eerst het plan en begin dan direct, zonder te vragen.
          - Maak geen plan voor een vraag, een kleine wijziging of iets wat in één of twee stappen klaar is, en niet voor het doorlopen of maken van een testflow.
          - Een stap is een afgerond stuk werk dat de gebruiker herkent, in gewone taal; geen losse opdracht of bestand. Neem controleren (bouwen, testen) op als stap als dat erbij hoort. Meestal is drie tot tien stappen genoeg.
          - Zet een stap op bezig als je eraan begint en meteen op klaar als hij af en gecontroleerd is, niet pas aan het eind en niet meerdere tegelijk. Lukt een stap niet, laat hem dan open en zeg waarom. Is hij niet nodig, zet hem op overgeslagen met de reden.
          - Het plan van de gebruiker gaat voor. Voer een geannuleerde of verwijderde stap nooit uit, ook niet als deel van een andere stap, en zet hem niet terug. Heeft een andere stap hem echt nodig, zeg dat dan.
          - Blijkt onderweg meer nodig, voeg dan stappen toe met change_plan. Hoort een nieuwe vraag bij het lopende plan, vul dat dan aan in plaats van een nieuw plan te maken.
          - Som het plan niet nog eens op in je antwoord. Noem stappen bij hun omschrijving, niet bij hun code (s3).
        """;

    /// <summary>The extra instructions for Claude in a project, after Vox's own.</summary>
    public static string Guide(string folder, bool wholeComputer = false, bool auto = false, bool screen = true)
    {
        var guide = $"""
            ## Werken in een project
            - Je werkt in de projectmap {folder} (de gebruiker koos die in Vox). Je hebt je eigen tools om bestanden te lezen en te wijzigen en om opdrachten uit te voeren; je bent hier ook een programmeur, niet alleen een spraakassistent.
            - Lees eerst CLAUDE.md als die er is, en houd je aan wat daar staat.
            - Je Bash-tool is Git Bash op Windows: POSIX-syntax, paden met /.
            - Bouwen, testen en starten mag je zonder te vragen als de gebruiker dat heeft toegestaan. Wordt een opdracht of bestandswijziging geweigerd, probeer het dan niet langs een andere weg: zeg kort wat je wilde doen en waarom, zodat de gebruiker kan beslissen.
            {PlanGuide}
            {ShotGuide}
            {(screen ? ScreenTestGuide : "- Je kunt het scherm nu niet bedienen (dat staat uit in Vox): test met opdrachten en bied geen test op het scherm of testflow aan.")}
            - {(wholeComputer ? "De gebruiker staat toe dat je in deze modus de hele computer bedient met de functies van Vox (bijv. de browser om iets op te zoeken of te testen). Blijf wel bij wat de gebruiker vraagt, en raak andere programma's alleen aan als dat voor de opdracht nodig is." : "Bedien alleen vensters van de app die je zelf startte, niet de andere programma's van de gebruiker; Vox weigert dat ook (open_url en open_app werken in deze modus niet). Draait de voorkant in de browser van de gebruiker, zeg er bij het aanbieden van een test dan bij dat die daarvoor bovenin het chatvenster 'Hele computer' kiest.")}
            - Je antwoord staat in een chatvenster dat markdown toont. In een project mag je dus wel opmaak gebruiken waar die helpt: korte alinea's, een lijst, **vet**, `code`, een tabel, een codeblok, en links naar bestanden als [App.cs](src/App.cs). Begin het slotantwoord met één of twee gewone zinnen: wat je veranderde en of de test slaagde; dat begin kan worden voorgelezen. Som gewijzigde bestanden niet op: Vox toont ze zelf onder je antwoord.
            - Eindig je je antwoord met een vraag aan de gebruiker (een keuze, een ontbrekend gegeven, of toestemming voor een logische vervolgstap), dan hoort die vraag altijd in dit blok, als allerlaatste, en niet ook nog in de tekst erboven. Vox maakt er knoppen van; een vraag in gewone tekst krijgt geen knoppen:
              ```vox-next
              {NextStepExample}
              ```
              Eén vraag, met één tot drie antwoorden van een paar woorden, je aanbeveling eerst. Een klik stuurt die woorden als antwoord van de gebruiker; typen kan ook altijd. Bij een open vraag geef je de waarschijnlijkste antwoorden. Heb je niets te vragen, laat het blok dan weg en verzin geen vraag. Bij een flow die de gebruiker vanuit Vox startte (het bericht begint dan met "Testflow" of "Flowstappen uitzoeken") gebruik je het nooit, en ook save_flow en flow_result niet: die flow houdt Vox zelf bij.
            """;
        if (auto)
            guide += """

                - De auto-modus staat aan: gewone opdrachten gaan door zonder dat de gebruiker ze bevestigt. Versturen (zoals git push) en onherstelbaar weggooien vraagt Vox nog wel. Blokkeert de automatische controle iets, omzeil dat dan niet: zeg wat je wilde doen en vraag het de gebruiker met het vox-next-blok. Bedien het scherm en andere apps alleen met de functies van Vox, nooit met een eigen script.
                """;
        if (IsVoxItself(folder))
            guide += """

                - Dit is de broncode van Vox zelf, terwijl Vox draait. Bouw alleen naar bin; nooit naar publish of release. Stop of vervang de draaiende Vox nooit. Start een test-Vox alleen als de gebruiker dat vraagt, uit bin (bijv. dotnet run --project src/Vox.App, op de achtergrond), dus ook niet voor een schermbeeld: die krijgt vanzelf een eigen instellingenmap en heeft dus nog geen sleutels of instellingen.
                """;
        return guide;
    }

    // ------------------------------------------------------------------ storage: recent folders and conversations

    /// <summary>For tests: another file than %APPDATA%\Vox\projects.json.</summary>
    internal static string? StorePathOverride { get; set; }
    private static string StorePath => StorePathOverride ?? Path.Combine(VoxPaths.AppDataDir, "projects.json");
    private static readonly object Sync = new();

    /// <summary>Recently used project folders that still exist, most recent first.</summary>
    public static IReadOnlyList<string> Recent()
    {
        lock (Sync)
            return (Load()["recent"] as JsonArray ?? []).Select(n => (string?)n).OfType<string>().Where(Directory.Exists).ToList();
    }

    /// <summary>Puts a folder at the top of the recent list.</summary>
    public static void Touch(string folder)
    {
        folder = Normalize(folder);
        lock (Sync)
        {
            var store = Load();
            var list = (store["recent"] as JsonArray ?? []).Select(n => (string?)n).OfType<string>()
                .Where(f => !string.Equals(f, folder, StringComparison.OrdinalIgnoreCase)).Prepend(folder).Take(MaxRecent);
            store["recent"] = new JsonArray(list.Select(f => (JsonNode)f).ToArray());
            Save(store);
        }
    }

    /// <summary>Takes a folder off the recent list (its kept conversation stays).</summary>
    public static void ForgetRecent(string folder)
    {
        folder = Normalize(folder);
        lock (Sync)
        {
            var store = Load();
            var list = (store["recent"] as JsonArray ?? []).Select(n => (string?)n).OfType<string>()
                .Where(f => !string.Equals(f, folder, StringComparison.OrdinalIgnoreCase));
            store["recent"] = new JsonArray(list.Select(f => (JsonNode)f).ToArray());
            Save(store);
        }
    }

    /// <summary>The conversation to continue in this folder with this Claude account, if Claude still has it.</summary>
    public static string? Conversation(string folder, string? account)
    {
        string? id;
        lock (Sync) id = (string?)(Load()["sessions"] as JsonObject)?[Key(folder, account)];
        if (id is null) return null;
        if (ConversationExists(id, account)) return id;
        RemoveConversation(folder, account, id); // Claude no longer has it
        return null;
    }

    /// <summary>
    /// The conversation this folder now continues; it joins the folder's list of conversations. When the CLI gave a
    /// resumed conversation a new id, <paramref name="replaces"/> is the old one: the list keeps one entry for it.
    /// </summary>
    public static void SaveConversation(string folder, string? account, string id, string? replaces = null)
    {
        lock (Sync)
        {
            var store = Load();
            var key = Key(folder, account);
            var sessions = store["sessions"] as JsonObject ?? new JsonObject();
            sessions[key] = id;
            store["sessions"] = sessions;
            var all = store["conversations"] as JsonObject ?? new JsonObject();
            var list = all[key] as JsonArray ?? new JsonArray();
            var old = list.OfType<JsonObject>().FirstOrDefault(c => (string?)c["id"] == (replaces ?? id))
                      ?? list.OfType<JsonObject>().FirstOrDefault(c => (string?)c["id"] == id);
            if (old is not null)
            {
                if ((string?)old["id"] != id) old.Remove("fork"); // the CLI made its own conversation of the copy
                old["id"] = id;
            }
            else list.Add(new JsonObject { ["id"] = id, ["created"] = DateTime.UtcNow.ToString("O") });
            all[key] = list;
            store["conversations"] = all;
            Save(store);
        }
    }

    /// <summary>
    /// A copy of a conversation of the user's own Claude Code (<see cref="AppConversations.Copy"/>) becomes the current
    /// conversation; the first request makes the CLI continue in a conversation of its own (<see cref="NeedsFork"/>).
    /// </summary>
    public static void SaveImported(string folder, string? account, string id, string title)
    {
        SaveConversation(folder, account, id);
        lock (Sync)
        {
            var store = Load();
            if (Entry(store, Key(folder, account), id) is not { } entry) return;
            entry["title"] = title;
            entry["fork"] = true;
            Save(store);
        }
    }

    public const string RewoundMark = " (vóór terugspoelen)";

    /// <summary>
    /// The user went back in a conversation: the folder continues with the shortened copy (null: with a new conversation)
    /// and the whole one stays in the list, marked so the two can be told apart.
    /// </summary>
    internal static void SaveRewound(string folder, string? account, string whole, string? copy, string? configDir = null)
    {
        var first = ConversationFile(whole, account, configDir) is { } file ? TitleOf(file) : null;
        lock (Sync)
        {
            var store = Load();
            var key = Key(folder, account);
            var sessions = store["sessions"] as JsonObject ?? new JsonObject();
            store["sessions"] = sessions;
            var all = store["conversations"] as JsonObject ?? new JsonObject();
            store["conversations"] = all;
            var list = all[key] as JsonArray ?? new JsonArray();
            all[key] = list;
            var old = list.OfType<JsonObject>().FirstOrDefault(c => (string?)c["id"] == whole);
            if (old is null) list.Add(old = new JsonObject { ["id"] = whole, ["created"] = DateTime.UtcNow.ToString("O") });
            var title = (string?)old["title"] is { Length: > 0 } known ? known : first;
            if (title is not null && title.EndsWith(RewoundMark, StringComparison.Ordinal)) title = title[..^RewoundMark.Length];
            if (title is not null) old["title"] = title + RewoundMark;
            if (copy is null) sessions.Remove(key);
            else
            {
                var entry = new JsonObject { ["id"] = copy, ["created"] = DateTime.UtcNow.ToString("O") };
                if (title is not null) entry["title"] = title;
                if (old["fork"] is not null) entry["fork"] = true; // taken over from Claude Code and not started yet
                list.Add(entry);
                sessions[key] = copy;
            }
            Save(store);
        }
    }

    /// <summary>Whether this conversation is a copy the CLI has not made its own yet.</summary>
    public static bool NeedsFork(string folder, string? account, string id)
    {
        lock (Sync) return Entry(Load(), Key(folder, account), id)?["fork"] is not null;
    }

    /// <summary>The ids of the conversations Vox keeps for this folder.</summary>
    public static IReadOnlySet<string> KnownIds(string folder, string? account)
    {
        lock (Sync)
            return ((Load()["conversations"] as JsonObject)?[Key(folder, account)] as JsonArray ?? []).OfType<JsonObject>()
                .Select(c => (string?)c["id"]).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static JsonObject? Entry(JsonObject store, string key, string id) =>
        ((store["conversations"] as JsonObject)?[key] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(c => (string?)c["id"] == id);

    /// <summary>Deletes the copy Vox made to continue from (never a conversation the CLI wrote itself).</summary>
    internal static void DeleteCopy(string id, string? account)
    {
        try { if (ConversationFile(id, account) is { } file) File.Delete(file); }
        catch (Exception ex) { VoxLog.Write("Kopie van gesprek niet verwijderd: " + ex.Message); }
    }

    /// <summary>"Nieuw gesprek": the next start in this folder begins a fresh conversation. The current one stays in the list.</summary>
    public static void ForgetConversation(string folder, string? account)
    {
        lock (Sync)
        {
            var store = Load();
            var key = Key(folder, account);
            if (store["sessions"] is not JsonObject sessions || sessions[key] is not { } current) return;
            // An older store had no list: keep the conversation that is set aside.
            var all = store["conversations"] as JsonObject ?? new JsonObject();
            var list = all[key] as JsonArray ?? new JsonArray();
            if ((string?)current is { } id && !list.OfType<JsonObject>().Any(c => (string?)c["id"] == id))
                list.Add(new JsonObject { ["id"] = id, ["created"] = DateTime.UtcNow.ToString("O") });
            all[key] = list;
            store["conversations"] = all;
            sessions.Remove(key);
            Save(store);
        }
    }

    /// <summary>Continue this conversation of the folder (from the list) at the next request.</summary>
    public static void SelectConversation(string folder, string? account, string id) => SaveConversation(folder, account, id);

    /// <summary>Takes a conversation off the folder's list (Claude's own file stays); when it is the current one, the next request starts fresh.</summary>
    public static void RemoveConversation(string folder, string? account, string id)
    {
        lock (Sync)
        {
            var store = Load();
            var key = Key(folder, account);
            if (store["conversations"] is JsonObject all && all[key] is JsonArray list)
                foreach (var c in list.OfType<JsonObject>().Where(c => (string?)c["id"] == id).ToList()) 
                {
                    if (c["fork"] is not null) DeleteCopy(id, account); // never started: only Vox's own copy
                    list.Remove(c);
                }
            if (store["sessions"] is JsonObject sessions && (string?)sessions[key] == id) sessions.Remove(key);
            Save(store);
        }
    }

    /// <summary>
    /// The kept conversations of a folder, most recently used first: the ones Claude still has, with a title (the first
    /// request) and when they were last used. The titles are read once from Claude's files and kept.
    /// </summary>
    public static IReadOnlyList<ProjectConversation> Conversations(string folder, string? account, int max = 30, string? configDir = null)
    {
        List<(string Id, string? Title)> entries;
        string? current;
        var key = Key(folder, account);
        lock (Sync)
        {
            var store = Load();
            current = (string?)(store["sessions"] as JsonObject)?[key];
            entries = ((store["conversations"] as JsonObject)?[key] as JsonArray ?? []).OfType<JsonObject>()
                .Select(c => ((string?)c["id"] ?? "", (string?)c["title"])).Where(c => c.Item1.Length > 0).ToList();
        }
        if (current is not null && !entries.Any(e => e.Id == current)) entries.Add((current, null));
        var result = new List<ProjectConversation>();
        var titles = new Dictionary<string, string>();
        foreach (var (id, title) in entries)
        {
            if (ConversationFile(id, account, configDir) is not { } file) continue;
            var t = title;
            if (string.IsNullOrEmpty(t) && TitleOf(file) is { } found) titles[id] = t = found;
            DateTime used;
            try { used = File.GetLastWriteTimeUtc(file); } catch { used = DateTime.MinValue; }
            result.Add(new ProjectConversation(id, string.IsNullOrEmpty(t) ? "(nog zonder vraag)" : t!, used, id == current));
        }
        if (titles.Count > 0)
            lock (Sync)
            {
                var store = Load();
                foreach (var c in ((store["conversations"] as JsonObject)?[key] as JsonArray ?? []).OfType<JsonObject>())
                    if ((string?)c["id"] is { } id && titles.TryGetValue(id, out var title)) c["title"] = title;
                Save(store);
            }
        return result.OrderByDescending(c => c.LastUsedUtc).Take(max).ToList();
    }

    /// <summary>The first request in a conversation file, as one short line (a test flow as its short form).</summary>
    internal static string? TitleOf(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            for (int n = 0; n < 400 && reader.ReadLine() is { } line; n++)
            {
                if (!line.Contains("\"type\":\"user\"") || line.Contains("\"tool_result\"") || line.Contains("\"isMeta\":true")) continue;
                if (JsonNode.Parse(line) is not JsonObject ev || (string?)ev["type"] != "user" || ev["isSidechain"] is JsonValue sc && sc.TryGetValue<bool>(out var side) && side) continue;
                var content = ev["message"]?["content"];
                var text = content is JsonValue v && v.TryGetValue<string>(out var s) ? s
                    : string.Concat((content as JsonArray ?? []).OfType<JsonObject>().Where(b => (string?)b["type"] == "text").Select(b => (string?)b["text"] ?? ""));
                if (ProjectTranscript.UserText(text) is not { } said)
                {
                    if (AttachedImage.In(ev) is { Count: > 0 } images) return AttachedImage.Label(images.Count);
                    continue;
                }
                if (VoxMessages.IsOurs(said)) continue;
                var title = ProjectFlows.ShortForm(said) ?? string.Join(' ', said.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                return title.Length > 70 ? title[..70].TrimEnd() + "…" : title;
            }
        }
        catch { }
        return null;
    }

    internal static string Key(string folder, string? account) => (account ?? "") + "|" + Normalize(folder).ToLowerInvariant();

    /// <summary>
    /// Whether the CLI still has a conversation: its transcript, &lt;config&gt;\projects\&lt;folder&gt;\&lt;id&gt;.jsonl. Without it,
    /// --resume would stop the CLI with an error; a missing one starts fresh instead.
    /// </summary>
    internal static bool ConversationExists(string id, string? account, string? configDir = null) => ConversationFile(id, account, configDir) is not null;

    /// <summary>The CLI's own file of a kept conversation (one JSON message per line), or null.</summary>
    public static string? ConversationFile(string id, string? account, string? configDir = null)
    {
        if (!Guid.TryParse(id, out _)) return null;
        // The CLI runs shielded (no CLAUDE_* of Vox's own environment): an account's folder, or the default ~/.claude.
        configDir ??= ClaudeAccounts.ConfigDir(account) ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        var projects = Path.Combine(configDir, "projects");
        try
        {
            return Directory.Exists(projects)
                ? Directory.EnumerateDirectories(projects).Select(d => Path.Combine(d, id + ".jsonl")).FirstOrDefault(File.Exists)
                : null;
        }
        catch { return null; }
    }

    private static JsonObject Load()
    {
        try { return File.Exists(StorePath) ? JsonNode.Parse(File.ReadAllText(StorePath)) as JsonObject ?? new() : new(); }
        catch (Exception ex) { VoxLog.Write("projects.json kon niet worden gelezen: " + ex.Message); return new(); }
    }

    private static void Save(JsonObject store)
    {
        try { File.WriteAllText(StorePath, store.ToJsonString(new JsonSerializerOptions { WriteIndented = true })); }
        catch (Exception ex) { VoxLog.Write("projects.json kon niet worden opgeslagen: " + ex.Message); }
    }
}

/// <summary>A kept conversation of a project, for the list "Gesprekken".</summary>
public sealed record ProjectConversation(string Id, string Title, DateTime LastUsedUtc, bool Current);
