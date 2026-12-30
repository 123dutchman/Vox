# Vox projectmodus: ontwikkelen met Claude in een projectmap

> **Doel:** in Vox (pc) kun je optioneel een projectmap kiezen. Claude werkt dan als Claude Code in die map: code lezen en aanpassen, bouwen en tests draaien. Met de functies van Vox kan Claude de gebouwde app daarna zelf starten, bekijken en bedienen om te testen. Je stuurt het met je stem of door te typen, net als nu.
>
> **Niet het doel:** een eigen code-editor of IDE in Vox. Er komt geen bestandsboom, diff-weergave of git-beheer. Daarvoor heb je je editor en de Claude-app.
>
> **Zonder projectmap verandert er niets.** Dan draait Claude zoals nu, afgeschermd, met alleen de functies van Vox.

---

## 1. Uitgangspunten

- **Alleen Claude via de Claude-CLI (abonnement).** Dat is Claude Code zelf, dus de codeertools, `CLAUDE.md` en het samenvatten van lange gesprekken zitten er al in. ChatGPT (Codex-CLI) kan later op dezelfde manier (§8).
- **Vox blijft de baas over het scherm.** Muis, toetsenbord en schermbeelden lopen alleen via de functies van Vox (`mcp__vox__*`), met de bestaande beveiligingen: `ConfirmGate`, `PointerGuard`, noodstop en muis-overname.
- **Vox beslist over de ingebouwde tools.** Toestemmingsvragen van de CLI (terminal, bestanden buiten de map) komen bij Vox binnen en gaan door dezelfde bevestigingspopup. Er komt geen `bypassPermissions`.
- **Jouw eigen Claude Code-instellingen blijven buiten Vox** (`~/.claude`: hooks, plugins, MCP-servers). Alleen de instellingen en `CLAUDE.md` van het project worden geladen. Zie vraag 2 in §9.
- **Persoonlijk gebruik.** Dit loopt over je eigen abonnement, net als de huidige Claude-route. Publiceer je Vox ooit, dan gaat dit er samen met die route uit.

---

## 2. Hoe het nu werkt en wat er verandert

| | Nu (`ClaudeCli.Arguments`) | Projectmodus |
|---|---|---|
| Werkmap | `%LOCALAPPDATA%\Vox\claude` (leeg) | De gekozen projectmap |
| Ingebouwde tools | `--tools ""` (alleen WebSearch indien toegestaan) | `Read Edit Write Glob Grep Bash` (+ WebSearch/WebFetch indien toegestaan) |
| Toestemming | `--permission-mode dontAsk`, alleen `mcp__vox` toegestaan | `--permission-mode acceptEdits` + `--permission-prompt-tool stdio`: vragen komen als `control_request` bij Vox (fase 0). Veilige lijst via `--allowedTools "Bash(dotnet build *)" …` |
| Instellingen | `--setting-sources ""` | `--setting-sources project` (`CLAUDE.md`, `.claude/settings.json` van het project) |
| Systeemprompt | `--system-prompt-file` (vervangt alles) | `--append-system-prompt-file` + `--system-prompt-snapshot off`: de codeerprompt van Claude Code blijft, de uitleg van Vox komt erbij, ook bij hervatten |
| Gesprek | `--no-session-persistence`, bij lang/koud een nieuw proces met samenvatting (`ConversationDigest`) | Bewaard per project; verder met `--resume <id>`. Inkorten doet de CLI zelf (auto-compact), dus Vox start geen nieuw proces meer |
| Denkniveau | `--effort low` (snel voor spraak) | Instelbaar, standaard `medium` |
| Omgeving | `Shield`: geen `CLAUDE*`/`ANTHROPIC_*`-variabelen | Ongewijzigd |
| MCP | `--strict-mcp-config`, alleen de Vox-server | Ongewijzigd: geen MCP-servers uit het project (`.mcp.json` wordt genegeerd) |

---

## 3. Opbouw van de code

| Bestand | Wat |
|---|---|
| `Vox.Core/Claude/ClaudeCli.cs` | `Arguments` en `Start` krijgen een `ClaudeCliOptions`-record (werkmap, tools, toestemmingsmodus, instellingsbronnen, prompt toevoegen of vervangen, resume-id, effort). De huidige aanroepen geven de afgeschermde standaard mee. Nieuw: `Respond(controlResponse)` en `Interrupt()` voor het control-protocol. |
| `Vox.Core/Claude/ClaudeProject.cs` (nieuw) | Eén project: map, naam, bewaarde sessie-id, of er een `CLAUDE.md` is, of het de Vox-map zelf is. Opslag in `%APPDATA%\Vox\projects.json` (recente projecten + sessie-id's). |
| `Vox.Core/Claude/ClaudePermissions.cs` (nieuw) | Beslisregels voor wat de CLI doorstuurt (§5, §10): popuptekst, altijd vragen of direct weigeren; plus de `--allowedTools`-regels van de veilige lijst. Puur en goed te testen. |
| `Vox.Core/Claude/ClaudeCliLiveConnection.cs` | Projectmodus: `control_request` (`can_use_tool`) afhandelen, ingebouwde tool-aanroepen en hun resultaat als actieregels doorgeven, geen vernieuwing via de samenvatting, onderbreken via `Interrupt()` in plaats van het proces te stoppen. |
| `Vox.Shared/ConfirmRules.cs` | Nieuwe soorten: `ImportantKind.Command` ("Opdracht uitvoeren?") en `ImportantKind.OutsideProject` ("Buiten het project?"). |
| `Vox.Core/VoxSettings.cs` | `ProjectFolder` (leeg = uit), `ProjectEffort`, `ProjectAllowSafeCommands`, `ProjectTestOwnWindowsOnly`. |
| `Vox.Core/VoxSession.cs` | Projectmodus doorgeven aan de Claude-verbinding, de Vox-uitleg aanvullen met de projectuitleg (§6), en opnieuw verbinden als de projectmap wisselt. |
| `Vox.App/SettingsWindow.xaml(.cs)` | Op het tabblad AI-modellen: blok "Project" met mapkiezer, recente projecten, denkniveau en de twee schakelaars. |
| `Vox.App/OverlayWindow.xaml(.cs)` | Projectnaam als label in de balk, met een menu om te wisselen of de projectmodus uit te zetten. Ingebouwde acties als regels ("Bewerkt `Foo.cs`", "Voert uit: `dotnet test`"). |
| `tests/Vox.Tests/ClaudeProjectTests.cs` (nieuw) | Argumenten, toestemmingsregels, parsing van control-berichten, opslag van projecten. |

---

## 4. Fases

### Fase 0: CLI-gedrag vastleggen (klein, eerst) — ✅ gedaan, zie §10

In een wegwerpmap met een klein voorbeeldproject (geen echte projecten van de gebruiker):

1. Kijken welke `control_request`-berichten de CLI met `--input-format stream-json --permission-prompts host` op stdout zet voor `can_use_tool`, en welk `control_response` hij terug verwacht. Reserve als dat niet werkt: `--permission-prompt-tool mcp__vox__approve` via de bestaande Vox-MCP-server.
2. Controleren dat `--resume <id>` samen met stream-json-invoer werkt en dat de sessie-id in het `system`/`init`-bericht staat.
3. Controleren dat `--setting-sources project` de `CLAUDE.md` van het project leest en `~/.claude` niet.
4. Kijken welke shell `Bash` op deze pc gebruikt (Git Bash of PowerShell) en of `dotnet build` daarmee werkt.
5. Het formaat van `tool_use`- en `tool_result`-blokken in de stream noteren, voor de actieregels.

Resultaat: een korte notitie onderaan dit plan en vaste voorbeeldberichten als testdata.

### Fase 1: projectmap kiezen — ✅ gebouwd (21-12-2026), nog niet in de echte app bekeken

- Instellingen en `ClaudeProject` met opslag van recente projecten.
- Mapkiezer in de instellingen, label en wisselmenu in de overlay.
- De projectmodus werkt alleen als **Invoer: Claude** met abonnement. Bij een andere keuze is het blok uitgeschakeld en staat erbij waarom.
- Waarschuwing als de map geen git-repo is: wijzigingen zijn dan niet makkelijk terug te draaien.

### Fase 2: Claude Code in de projectmap — ✅ gebouwd en met de echte CLI getest (21-12-2026)

Stand na fase 2: wat de CLI zou vragen, wordt nog geweigerd (`--permission-prompts none`). Claude kan dus lezen, bestanden in de map aanpassen, de veilige lijst gebruiken en alleen-lezen-opdrachten draaien. Al het andere komt in fase 3 als vraag in de popup. De `--allowedTools`-regels van de veilige lijst en de altijd-vragen-regels (`--settings`, zie §10) zitten er al in.

- `ClaudeCliOptions` en het starten in projectmodus.
- Sessie-id per project bewaren en verder met `--resume`. "Nieuw gesprek" in het overlaymenu begint een nieuwe sessie.
- Geen `RenewIfNeeded` in projectmodus. De contextgrootte blijft wel in het log staan.
- Systeemprompt: de bestaande Vox-instructies plus §6, via `--append-system-prompt-file`.

### Fase 3: toestemming via Vox — ✅ gebouwd en met de echte CLI getest (21-12-2026), zie §11

- `control_request` → `ClaudePermissions.Decide` → toestaan, weigeren of `ConfirmGate.Ask` (popup, Enter/Esc, met Gemini ook ja/nee).
- Geen antwoord binnen de bestaande `AnswerTimeout`: geweigerd, met de reden terug naar Claude.
- `control_cancel_request` van de CLI (bijv. na een onderbreking): de openstaande popup sluit zonder antwoord.
- Wordt iets geweigerd, dan meldt Vox dat in de overlay en krijgt Claude te horen dat het niet mocht.

### Fase 4: overlay, spraak en stoppen — ✅ gebouwd en getest, behalve stem (zie §11)

- Ingebouwde tool-aanroepen worden actieregels met ✓/✗, net als de Vox-functies. Bij "debugberichten tonen" komen ze ook in de geschiedenis.
- **Spraak:** lange taken praten niet door. Tussentekst verschijnt alleen als tekst; alleen het slotantwoord wordt voorgelezen. Duurt een beurt langer dan 30 seconden, dan toont de balk "Claude werkt aan je project (2 min, 14 stappen)".
- **Stoppen:** de noodstop en "stop" zeggen sturen een `interrupt` naar de CLI. Het gesprek blijft bestaan en je kunt meteen bijsturen. Pas als de CLI niet reageert, wordt het proces gestopt.
- Typen tijdens een lopende beurt wordt bijsturen: het bericht gaat direct naar de CLI, die het na de huidige stap leest.

### Fase 5: testen met computerbesturing — ✅ gebouwd; bewaker en opruimen getest, volledige klikproef nog niet (zie §11)

- Projectuitleg (§6) over hoe Claude de app test.
- **Alleen eigen testvensters** (`ProjectTestOwnWindowsOnly`, standaard aan): klikken, typen en `click_element` mogen alleen in vensters van processen die vanuit de projectmap zijn gestart (pad van de exe onder de projectmap, of een kindproces van de CLI). Een ander venster in beeld: Vox weigert en zegt waarom. Dit komt bij `PointerGuard`/`ToolExecutor`, zodat Claude er niet omheen kan praten.
- Na de test sluit Claude de app die hij zelf startte. Vox ruimt bij het einde van het gesprek ook achtergebleven processen op die de CLI startte, en alleen die.
- **De Vox-map zelf als project:** Vox herkent dat. Claude mag dan bouwen naar `bin`, maar niet naar `publish` of `release`. De draaiende Vox wordt nooit vervangen of gestopt. Een test-Vox start met een eigen instellingenmap zodat hij jouw instellingen niet raakt.

### Fase 6: testen en proef — deels gedaan (zie §11)

- Unit-tests (§3) en de bestaande testset blijven groen.
- Handmatige proef op een klein voorbeeldproject (bijv. een WPF-app met één knop en een tekstveld): "maak de knop groen en test of hij nog werkt". Met een synthetisch scherm, zonder echte apps van de gebruiker in beeld.
- Daarna een proef op een echt project van de gebruiker, alleen als die dat zelf start.

---

## 5. Toestemmingsregels (standaard)

| Tool / situatie | Besluit |
|---|---|
| `Read`, `Glob`, `Grep` binnen de projectmap | Toestaan |
| `Read` buiten de projectmap | Vragen ("Buiten het project?") |
| `Edit`, `Write` binnen de projectmap | Toestaan (`acceptEdits`); git maakt het terug te draaien |
| `Bash`: `touch`, `cp`, `mkdir` binnen de map | Toegestaan door de CLI zelf (`acceptEdits`, §10) |
| `Bash`: verwijderen (`rm`, `rmdir`…) en git dat werk weggooit (`push`, `reset`, `clean`, `checkout`, `restore`, `rebase`…) | Altijd vragen: `ask`-regels via `--settings` (`ClaudeProject.AlwaysAskRules`). Zonder die regels voert `acceptEdits` zelfs `rm -rf` in de map zonder vraag uit |
| `Edit`, `Write` buiten de projectmap, of in `.git`, `.claude/settings*.json`, `.env`, sleutelbestanden | Vragen; `.git`-intern altijd weigeren |
| `Bash`: alleen-lezen (`git status/diff/log`, `ls`, `cat`…) | Toegestaan door de CLI zelf; komt niet bij Vox (§10) |
| `Bash`: veilige lijst (`dotnet build/test/run`, `npm test/run`…) | Als `ProjectAllowSafeCommands` aan staat: als `--allowedTools`-regels aan de CLI meegegeven. Anders vragen |
| `Bash`: al het andere, en elke opdracht met een variabele | Vragen, met de opdracht letterlijk in de popup |
| `Bash`: `git push`, `git reset --hard`, `rm -rf`, `del /s`, `Remove-Item -Recurse`, `format`, registry, `shutdown`, installeren (`winget`, `npm i -g`, `choco`) | Altijd vragen (staan nooit op de veilige lijst) |
| Opdrachten aan elkaar geplakt (`&&`, `;`, `|`) | De CLI splitst ze zelf; alleen als elk deel is toegestaan loopt het zonder vraag |
| `WebFetch` | Vragen, als zoeken op het web is toegestaan |
| Vox-functies (`mcp__vox__*`) | Zoals nu: hun eigen `ConfirmGate`-regels |

---

## 6. Extra uitleg voor Claude in projectmodus (concept)

```
## Werken in een project
- Je werkt in de projectmap <map>. Lees eerst CLAUDE.md als die er is.
- Je kunt code lezen en wijzigen en opdrachten uitvoeren. Vox vraagt de gebruiker om toestemming waar nodig;
  wordt iets geweigerd, ga er niet omheen maar vraag wat de gebruiker wil.
- Testen: bouw, start de app op de achtergrond, wacht tot het venster er is (list_windows), bedien het met
  click_element of click_at en controleer het resultaat met het schermbeeld. Sluit de app daarna.
- Bedien alleen vensters van de app die je zelf startte. Andere vensters zijn niet van jou.
- Antwoord aan het eind kort en in spreektaal: wat je veranderde en of de test slaagde. Geen codeblokken in
  het slotantwoord; het kan worden voorgelezen.
```

---

## 7. Risico's

- **Veel macht samen.** Terminal + muis + toetsenbord. Daarom: vragen via Vox, de vaste lijst met altijd-vragen, alleen eigen testvensters en de noodstop met `interrupt`.
- **Prompt-injectie** via bestanden, webpagina's of app-teksten in beeld. De regels in §5 en `ConfirmGate` werken op wat Vox zeker weet (opdracht, pad, knopnaam), niet op wat Claude zegt.
- **Gebruik van je abonnement.** Ontwikkeltaken zijn veel langer dan spraakopdrachten. Het log toont tokens per beurt; de overlay kan een teller tonen.
- **Het control-protocol van de CLI kan veranderen.** Fase 0 legt het vast in tests; bij een fout meldt Vox "werk de Claude-CLI bij" in plaats van stil te falen.
- **Spraak en lange taken.** Minutenlang niets horen voelt kapot aan; daarom de voortgangsregel in de balk en een kort geluid of zin als de beurt klaar is.

---

## 8. Later

- Projectmodus ook bij **Besturing: Claude** (Gemini praat, Claude werkt in het project). Daarvoor moet `ClaudeCliComputerUseAgent` langere taken aankunnen dan 40 stappen / 5 minuten.
- Met je stem van project wisselen: "werk aan project Vox".
- Dezelfde modus voor ChatGPT via de Codex-CLI (die heeft ook een werkmap en sandbox).
- Een git-checkpoint vóór elke beurt, zodat "draai dat terug" met één opdracht kan.

---

## 9. Open vragen voor de gebruiker

1. **Alleen Claude**, of ook ChatGPT in de eerste versie? Voorstel: alleen Claude.
2. **Je eigen Claude Code-instellingen** (`~/.claude/CLAUDE.md`, hooks, plugins) buiten laten, of de persoonlijke `CLAUDE.md` wel laden? Voorstel: buiten laten, alleen het project.
3. **Veilige terminalopdrachten** (bouwen, testen, git status) zonder vragen? Voorstel: ja, aan te zetten in de instellingen.
4. **Alleen eigen testvensters** standaard aan? Voorstel: ja.

---

## 10. Resultaten fase 0 (21-12-2026, Claude-CLI 2.1.352)

Getest met een wegwerpproject (`%TEMP%\vox-fase0\proj`: git-repo, `CLAUDE.md` met een codewoord, `.claude/settings.json` met een env-variabele, een `.mcp.json`, een dotnet-consoleapp), model `claude-haiku-5-5`, effort `low`. Elf korte runs.

### Wat werkt

| Vraag | Uitkomst |
|---|---|
| Toestemmingsvragen naar Vox | **Ja, met `--permission-prompt-tool stdio`.** Alleen `--permission-prompts host` is niet genoeg: dan weigert de CLI stil ("This command requires approval", `source: config`). Een `initialize`-handshake is niet nodig. |
| Toestaan / weigeren | `control_response` met `behavior: allow` + `updatedInput`, of `behavior: deny` + `message`. De `message` komt letterlijk bij Claude als foutresultaat; Claude probeert het dan niet opnieuw en vraagt wat de gebruiker wil. |
| Onderbreken | `control_request` `interrupt` werkt tijdens een lopende opdracht (de `ping` werd gestopt, geen achtergebleven proces) en tijdens een openstaande vraag. In dat laatste geval stuurt de CLI **`control_cancel_request`** met de `request_id`: Vox moet dan de popup sluiten. Na een onderbreking eindigt de beurt met `stop_reason: tool_use`; het gesprek gaat gewoon verder. |
| Hervatten | `--resume <session_id>` werkt met stream-json; de sessie-id staat in het `system`/`init`-bericht en in elk `result`. Claude wist de eerdere opdracht nog. |
| Extra prompt bij hervatten | **Wordt standaard genegeerd**: de CLI bewaart de systeemprompt van de eerste beurt (`--system-prompt-snapshot on`). Met **`--system-prompt-snapshot off`** geldt de actuele Vox-uitleg ook na hervatten (getest). |
| `CLAUDE.md` van het project | Geladen met `--setting-sources project`. |
| `.claude/settings.json` van het project | Geladen (env-variabele zichtbaar in Bash). |
| `.mcp.json` van het project | Genegeerd door `--strict-mcp-config` (`mcp_servers: []`). |
| Shell van `Bash` | Git Bash (`C:\Program Files\Git\bin\bash.exe`, bash 5.3). `dotnet build` werkt. De uitleg voor Claude moet zeggen: POSIX-syntax, Windows-paden met `/`. |

### Wat de CLI zelf al beslist (komt niet bij Vox)

- **Alleen-lezen-opdrachten** zoals `git status` staat de CLI zelf toe (`reason_type: subcommandResults`). Ze komen dus nooit als vraag bij Vox; wel als `tool_use` in de stroom, voor de actieregels.
- **Bewerken binnen de map** staat `acceptEdits` toe (`reason_type: mode`).
- **Regels uit `--allowedTools`** (`Bash(ping *)`) worden zonder vraag uitgevoerd. De CLI splitst samengestelde opdrachten zelf; de veilige lijst kan dus gewoon als `--allowedTools`-regels mee, in plaats van eigen parsing in Vox.

### Wat wel bij Vox komt (`can_use_tool`)

- Elke andere `Bash`-opdracht (`decision_reason: "This command requires approval"`), ook `dotnet build`.
- **Opdrachten met een variabele** (`echo $X`): altijd een vraag (`"A variable in this command can't be checked before it runs"`), ook als ze op de veilige lijst passen.
- **Lezen of schrijven buiten de map**: `decision_reason_type: "workingDir"`, met het pad in `input.file_path`.
- **Schrijven in `.claude/settings.json`**: altijd een vraag, ook met `acceptEdits`.

`ClaudePermissions` (§3) beslist dus alleen over wat de CLI doorstuurt: welke popuptekst, of het altijd gevraagd moet worden, en wat direct geweigerd wordt (bijv. `.git`-intern).

### Aanvulling na fase 2: wat `acceptEdits` zelf toestaat

Gemeten met `--permission-prompts none`, één opdracht per sessie:

| Opdracht in de projectmap | Zonder `ask`-regels | Met `ask`-regels via `--settings` |
|---|---|---|
| `touch`, `cp`, `mkdir` | toegestaan | toegestaan |
| `rm bestand`, **`rm -rf map`** | **toegestaan** | geweigerd (wordt in fase 3 een vraag) |
| `cd sub && rm -f ../x`, `dotnet build && rm x` | — | geweigerd (de CLI controleert elk deel) |
| `find . -delete`, `mv`, `git commit`, `git clean` | geweigerd | geweigerd |
| `touch ../buiten.txt` (buiten de map) | geweigerd | geweigerd |

De `ask`-regels winnen dus van `acceptEdits`. Ze staan in `ClaudeProject.AlwaysAskRules` en gaan als `--settings '{"permissions":{"ask":[…]}}'` mee; dat werkt naast `--setting-sources project`.

Verder: na een automatische weigering zegt de CLI tegen Claude dat niemand toestemming kan geven. Haiku probeerde daarna in dezelfde sessie geen enkele Bash-opdracht meer. Fase 3 lost dat op, omdat Vox dan echt antwoordt.

### Niet bruikbaar

- **`--restricted`**: houdt de bestandstools hard binnen de map en laat schrijven naar instellingen of git alleen via de vraag toe. Maar het laadt de **`CLAUDE.md` niet**. Niet gebruiken; Vox doet hetzelfde via `workingDir`-vragen.

### Overige punten

- De CLI laadt altijd zijn eigen ingebouwde plugins (`cc-plugin-*`). Plugins, hooks en MCP-servers van de gebruiker niet.
- Projectsessies worden opgeslagen in `~/.claude/projects/<map>`. Ze verschijnen dus ook in de eigen `claude --resume`-lijst van de gebruiker voor die map.
- De CLI laadt geen `CLAUDE.md` uit mappen die op een scratchpad van een Claude-sessie lijken (`…\claude\s\<12 cijfers>\scratchpad`). Testprojecten voor Vox moeten daarbuiten staan.
- Een nieuwe sessie kost ongeveer 9.000 tokens aan systeemprompt (daarna uit de cache).
- Na `interrupt` en het sluiten van stdin eindigde de CLI met exitcode 1, zonder foutuitvoer. Vox moet dat niet als crash melden.

### Voorbeeldberichten (ingekort, paden geanonimiseerd)

```jsonc
// CLI → Vox: vraag om een opdracht
{"type":"control_request","request_id":"cd3ae08d-…","request":{"subtype":"can_use_tool","tool_name":"Bash","display_name":"Bash",
 "input":{"command":"dotnet build Proef --nologo -v q","description":"Build the Proef project quietly"},
 "description":"Build the Proef project quietly",
 "permission_suggestions":[{"type":"addRules","rules":[{"toolName":"Bash","ruleContent":"dotnet build *"}],"behavior":"allow","destination":"localSettings"}],
 "decision_reason":"This command requires approval","decision_reason_type":"other","tool_use_id":"toolu_01X9…"}}

// CLI → Vox: schrijven buiten de map
{"type":"control_request","request_id":"0ca70840-…","request":{"subtype":"can_use_tool","tool_name":"Write","display_name":"Write",
 "input":{"file_path":"C:\\Users\\gebruiker\\AppData\\Local\\Temp\\vox-fase0\\buiten.txt","content":"hoi"},
 "description":"~\\AppData\\Local\\Temp\\vox-fase0\\buiten.txt",
 "decision_reason":"Path is outside allowed working directories","decision_reason_type":"workingDir","tool_use_id":"toolu_01Ah…"}}

// Vox → CLI: toestaan / weigeren
{"type":"control_response","response":{"subtype":"success","request_id":"cd3ae08d-…","response":{"behavior":"allow","updatedInput":{"command":"dotnet build Proef --nologo -v q","description":"Build the Proef project quietly"}}}}
{"type":"control_response","response":{"subtype":"success","request_id":"7bd890d0-…","response":{"behavior":"deny","message":"De gebruiker weigerde dit in Vox."}}}

// Vox → CLI: onderbreken, en het antwoord
{"type":"control_request","request_id":"int-1","request":{"subtype":"interrupt"}}
{"type":"control_response","response":{"subtype":"success","request_id":"int-1","response":{"still_queued":[]}}}

// CLI → Vox: vraag vervalt (na interrupt)
{"type":"control_cancel_request","request_id":"61261bd8-…"}

// CLI → Vox: ingebouwde tool-aanroep (voor de actieregel) …
{"type":"assistant","message":{"content":[{"type":"tool_use","id":"toolu_01K6…","name":"Bash","input":{"command":"git status --short","description":"Show short git status"}}]},"session_id":"28b6e8e2-…"}
// … en het resultaat, met hoe de toestemming tot stand kwam
{"type":"user","message":{"content":[{"tool_use_id":"toolu_01K6…","type":"tool_result","content":"(Bash completed with no output)","is_error":false}]},
 "tool_result_meta":[{"id":"toolu_01K6…","permission_decision":{"decision":"accept","source":"config","reason_type":"subcommandResults"}}]}
```

Mogelijke waarden van `permission_decision.source` die we zagen: `config` (regels/modus van de CLI), `user_temporary` (Vox stond toe), `user_reject` (Vox weigerde).

---

## 11. Resultaten fase 3 t/m 6 (21-12-2026, Claude-CLI 2.1.352, Haiku, effort low)

### Gebouwd

- **Fase 3:** projectmodus start nu met `--permission-prompt-tool stdio`. `ClaudePermissions.Decide` maakt van elke vraag een popup-tekst. De soorten zijn *Opdracht uitvoeren?*, *Verwijderen?* (rm, git clean/reset/checkout/restore/rebase/stash, branch -D, find -delete), *Versturen?* (git push), *Buiten het project?* en *Opslaan?* (Claude-instellingen). Bestanden in `.git` aanpassen wordt zonder vraag geweigerd. De vraag gaat altijd naar de popup, ook als "belangrijke stappen bevestigen" uit staat. Bij geen antwoord binnen 2 minuten wordt het geweigerd. Een `control_cancel_request` sluit de popup.
- **Fase 4:** de ingebouwde tools van Claude verschijnen als actieregels (▸/✓/✗) in Nederlands, met paden relatief aan het project. In de projectmodus zijn die regels altijd zichtbaar, niet alleen met debugberichten. Alleen het slotantwoord wordt voorgelezen. Na 30 s en daarna elke 30 s verschijnt "Claude werkt aan … (x min, n stappen). Noodstop onderbreekt." De noodstop stuurt `interrupt`. Typen tijdens een beurt gaat direct naar de CLI.
- **Fase 5:** instelling *Alleen eigen testvensters bedienen* (`ProjectTestOwnWindowsOnly`, standaard aan) via `ProjectWindowGuard`. Een venster telt alleen als het programma onder de projectmap draait of een (klein)kind van de CLI is; dat laatste wordt gecontroleerd op starttijd, zodat een hergebruikt proces-id niet meetelt. De controle zit in `ComputerTools.PrepareInputAsync` (alle toetsen, klikken op elementen en tekenen) en in `PointerGuard` (elk klik- en sleeppunt, ook met `other_window`). `open_url`, `open_app` en Computer Use worden geweigerd. Bij het afsluiten van de CLI ruimt Vox de programma's op die de CLI startte en die nog draaien.
- **De Vox-map zelf:** dit is dubbel afgedekt.
  - De CLI krijgt deny-regels mee: `Edit/Write(./publish/**)`, `dotnet publish`, `* publish *` en `*publish.ps1*`. Vox weigert daarnaast zelf publish-opdrachten en het stoppen van Vox (taskkill/Stop-Process met "vox").
  - Een test-Vox krijgt via `VOX_DATA_DIR` een eigen map (`%LOCALAPPDATA%\Vox\test-vox`) en een eigen single-instance-mutex, zodat hij naast je eigen Vox kan draaien.

### Getest met de echte CLI (harnas met de echte `ClaudeCliLiveConnection`)

| Proef | Resultaat |
|---|---|
| `rm -rf testmap3`, popup "nee" en daarna "ja" | Bij "nee" bleef de map staan en vroeg Claude netjes wat je wilt. Bij "ja" was de map weg. Na een weigering bleef Claude werken (het probleem uit §10 is weg). |
| `ping -n 90`, toegestaan, noodstop na 40 s | Voortgangsregel op 30 s. Na de noodstop was de ping direct weg, met "Onderbroken." De volgende beurt werkte meteen. |
| Popup open, noodstop na 20 s | De popup sloot ("vraag vervallen"), de beurt eindigde en de map bleef staan. |
| Bericht tijdens een lopende `ping -n 25` | Claude antwoordde "BIJGESTUURD" na afloop van de lopende opdracht. **Let op:** de CLI voegt zo'n bericht samen met de lopende beurt en stuurt maar één `result`. Vox telt daarom bij een `result` alle tot dan verstuurde berichten als afgehandeld. Een lopende opdracht wordt door bijsturen niet afgebroken; daarvoor is de noodstop. |
| Deny-regels voor de Vox-map, direct op de CLI | Write naar `publish/`, `dotnet publish`, `dotnet build -o publish` en `pwsh -File publish.ps1` werden alle vier zonder vraag geweigerd, ook al stond `dotnet build *` toe. In een nagemaakte Vox-map probeerde Claude het door de uitleg niet eens. |
| Achtergrondprogramma (`ping -n 300`, run_in_background), daarna afsluiten | Voor het afsluiten 1 ping, erna 0. |
| `ProjectWindowGuard` met een eigen testvenster (WinForms, gestart door cmd als stand-in voor de CLI) | Testvenster toegestaan. Taakbalk geweigerd. Met een andere CLI-id werd het testvenster geweigerd. Met de bewaker uit was alles toegestaan. |

Unit-tests: 371, allemaal groen, meerdere keren achter elkaar gedraaid. Een al bestaande race tussen `VisionTests` en `FreshnessTests` (gedeelde `ScreenFreshness`) is verholpen door beide in dezelfde testcollectie te zetten.

### Nog niet gedaan

- **De volledige proef in de echte Vox-app:** Claude bouwt een kleine WPF-app, start hem en klikt erin via de schermtools. Dat kan alleen in de draaiende Vox, die alleen de gebruiker start. Ook de nieuwe instellingen, de popup-teksten en de actieregels in de overlay zijn nog niet in de echte app bekeken.
- **Stem:** dat alleen het slotantwoord wordt voorgelezen is gebouwd, maar niet beluisterd (er is geen Nederlandse Windows-stem in de testomgeving).
- **Een proef op een echt project van de gebruiker:** alleen als de gebruiker die zelf start.

## 12. Chatvenster, eigen model en bereik (22-12-2026)

Gevraagd door de gebruiker na de eerste proef:

- **Chatvenster** (`ProjectChatWindow`). Een apart, verplaatsbaar en vergrootbaar venster met het hele gesprek, zoals Claude Code het toont:
  - verzoeken, antwoorden en samenvattingen van het denken (inklapbaar);
  - elke stap met opdracht, uitvoer en ✓/✗;
  - diffs in rood en groen;
  - meldingen over toestemming, noodstop en samenvatten.
  - Bovenaan staan de gewijzigde bestanden met +/−. Klikken springt naar de wijziging, dubbelklikken toont het bestand in Verkenner.
  - Verder: model, denkniveau, bereik, de gespreksgrootte tegen 400k, noodstop, nieuw gesprek, "altijd bovenop" en een invoerveld (Enter verstuurt; tijdens het werk stuurt het bij).
  - Positie en zichtbaarheid worden bewaard. Alleen de schermafbeeldingen van Vox zelf laten het venster weg (§23), en het is doorklikbaar terwijl Vox klikt.
- **Bron:** `ProjectTranscript` (Vox.Core).
  - Live gevoed met de stream-json-berichten van de CLI.
  - Na een herstart gevuld uit het eigen gespreksbestand van de CLI (`<config>/projects/<map>/<id>.jsonl`, dezelfde berichtvorm, met `toolUseResult`).
  - Diffs komen uit `structuredPatch`.
  - Het denken is zichtbaar dankzij `"showThinkingSummaries": true` in de meegegeven settings (zonder die instelling komen denkblokken leeg binnen).
- **Samenvatten bij 400k:** `CLAUDE_CODE_AUTO_COMPACT_WINDOW=400000` voor de CLI in de projectmodus (het contextvenster is 1M).
- **Eigen model:** `ProjectModel` (standaard Opus 5.5), los van `ClaudeModel`. Het denkniveau stond al los, standaard medium. Instelbaar op drie plekken: in de instellingen, in het projectmenu van de balk en bovenin het chatvenster. Een wijziging start de CLI opnieuw met `--resume`; het gesprek loopt door.
- **Bereik:** "Alleen het project" (de vensterbewaker, `open_url`/`open_app` geweigerd) of "De hele computer" (geen bewaker, en een aangepaste uitleg aan Claude). De instelling is `ProjectTestOwnWindowsOnly`.
- **Gevonden en verholpen:** korte Windows-padnamen (`C:\Users\THOMAS~1`). Een map met een korte naam gaf toestemmingsvragen voor bestanden in het project zelf. `Normalize` en `IsInside` gebruiken nu de lange naam.
- **Getest:**
  - Live met Haiku: bewerken, nieuw bestand en lezen. Het transcript en de geschiedenis uit het gespreksbestand kwamen overeen, met diff en bestandenlijst, en er waren 0 vragen.
  - Het venster is offscreen gerenderd met een nagemaakt gesprek en bekeken.
  - Unit-tests: 387, allemaal groen.

## 13. Flows en stoppen met de muis (22-12-2026)

- **Flows:** een uitklapbaar paneel links aan het chatvenster (knop "Flows").
  - Met + maak je een happy of unhappy flow: naam, beschrijving (optioneel), soort, stappen met "wat moet ik doen?" en een optionele controle (stappen kun je verwijderen), en een optioneel einddoel.
  - De lijst toont per flow een afspeelknop, bewerken en verwijderen, en de laatste uitslag (geslaagd, mislukt, onderbroken).
  - Opslag: `%APPDATA%\Vox\flows\<map>-<hash>.json`, dus niets in de repository van het project.
  - Afspelen stuurt Claude een opdracht (`ProjectFlows.Request`): de app starten, de stappen via de schermfuncties van Vox doen, na elke controle naar het scherm kijken, niets aan de code veranderen, en afsluiten met "Uitslag: GESLAAGD/MISLUKT". Een unhappy flow slaagt als de app de fout netjes afhandelt.
  - In het gesprek staat de opdracht als één regel ("▶ Testflow …"); de hele opdracht staat in de tooltip.
- **Stoppen met de muis werkte niet door bij Claude.** `StopForMouse` stopte alleen de stap die liep. Kwam de muisbeweging tussen twee stappen, of werkte Claude in de CLI verder, dan ging de beurt gewoon door (log 22-12 07:44: drie keer "Gestopt", en daarna nog klikken en typen). Nu doen muis, gesproken stop en noodstop drie dingen:
  - de Claude-CLI onderbreken;
  - alle verdere stappen van die beurt weigeren (`_halted`, tot de beurt eindigt of de gebruiker iets nieuws vraagt);
  - de "Controle na afloop" overslaan, omdat die het model de taak alsnog liet afmaken.
- **In de projectmodus** telt "tussen twee stappen" nog maar 30 s na de laatste schermstap. Een lange build zonder schermwerk stop je dus niet per ongeluk door de muis te pakken; daarvoor is de noodstop.
- **Getest:**
  - Unit-tests: 401, allemaal groen.
  - Het paneel (lijst en editor) is offscreen gerenderd en bekeken.
  - Een flow die echt doorlopen wordt kan alleen in de draaiende Vox (de schermfuncties lopen via Vox), dus die is nog niet gedaan.

## 14. Flowstappen genereren, en de foutmelding per stap (22-12-2026)

- **Stappen genereren** zit in de flow-editor. Je geeft een instructie, bijvoorbeeld "maak een template aan, kijk of hij in het overzicht staat, verwijder hem en kijk of hij weg is".
  - Claude voert die zelf uit in de draaiende app (`ProjectFlows.GenerateRequest`) en schrijft per klik of invoer één stap, in woorden die naar zichtbare tekst verwijzen, met controles waar nodig.
  - De stappen komen terug in een ```` ```vox-flow ```` JSON-blok (`ParseGenerated`, dat ook een json-blok of een los object accepteert). Ze komen in de editor terecht en zijn daarna gewoon te bewerken.
  - De instructie blijft bij de flow bewaard, voor "Opnieuw genereren".
- **Fout "Specified index is already in use"** kwam als pop-up bij elke afgeronde stap. De oorzaak was `EntriesPanel.Children[i] = view` in `ProjectChatWindow.Replace`; WPF staat dat niet toe. Nu gebeurt het met `RemoveAt` en daarna `Insert`. Updates van het chatvenster en het flowpaneel worden voortaan gelogd en nooit meer als pop-up getoond. De render-proef bevat nu ook live bijwerken.

## 15. Flow opslaan bij genereren, en bewaarde gesprekken per project (22-12-2026)

- **Genereren slaat de flow meteen op.** Zonder naam krijgt de flow een naam uit de instructie (`ProjectFlows.NameFrom`). Het paneel gaat terug naar de lijst, waar de flow "genereren…" toont. De stappen en het einddoel komen in de opgeslagen flow zodra Claude klaar is.
  - De oorzaak van "niet opgeslagen": een nieuw gesprek begon bij het verbinden opnieuw (`Begin` met id null), wat de transcript-Reset gaf. Die Reset wiste `_generating`, zodat het antwoord nergens heen ging.
  - Nu laat `Begin` hetzelfde (ook lege) gesprek staan. Reset breekt een lopende flow of generatie niet meer af. Het paneel zoekt het antwoord op tijd in plaats van op positie.
- **Gesprekken per project.** `projects.json` houdt per map en account een lijst `conversations` bij (id, aangemaakt, titel = eerste vraag).
  - "Nieuw gesprek" bewaart het huidige gesprek in die lijst.
  - De klok in het chatvenster en Project → Gesprekken tonen de lijst, met het nieuwste bovenaan (wijzigingsdatum van Claude's jsonl).
  - Klikken opent het gekozen gesprek (`SwitchProjectConversationAsync`: `--resume` bij de volgende vraag, de geschiedenis meteen in beeld).
  - "Uit de lijst halen" haalt alleen de verwijzing weg; Claude's eigen bestand blijft staan.
  - Krijgt een hervat gesprek van de CLI een nieuw id, dan vervangt dat de oude regel (`replaces`).

## 16. Klaar-signaal: neonblauwe rand (22-12-2026)

- Rond elk scherm flikkert kort (1,5 s) een neonblauwe lijn met gloed als Vox een opdracht af heeft (`EdgeFlash`).
  - Er is één doorklikbaar venster per scherm. Het pakt geen focus en blijft buiten Vox' eigen schermafbeeldingen.
  - Het flikkeren gaat zo: twee keer kort, even helder, dan uitfaden.
- Wanneer: `VoxSession.TaskFinished` vuurt als de opdracht iets deed (Vox-tools, of stappen van Claude Code) en echt klaar is.
  - Volgt er een "controle na afloop", dan wacht het signaal op het einde daarvan.
  - Het signaal komt niet bij een gewoon antwoord, niet als je stopte, en niet terwijl een achtergrondtaak nog loopt.
- Instelling: Bediening → "Blauwe rand rond het scherm laten oplichten als Vox klaar is" (standaard aan). Met "Laten zien" zie je hoe het eruitziet.

## 17. Gesprekken uit de normale Claude Code (22-12-2026)

- De klok in het chatvenster opent een lijst over het gesprek (`ProjectConversationsPanel`) met twee kopjes, "In Vox" en "Uit Claude Code", en een zoekveld op titel. Ook via Project → Gesprekken → "Uit Claude Code…".
- `AppConversations` leest `~/.claude/projects/<map>/*.jsonl`: ook submappen en worktrees van het project, met de titel uit de app. Gesprekken die door programma's zijn gestart (`entrypoint` sdk*) en gesprekken die al in Vox staan, vallen weg. Vox wijzigt deze bestanden nooit.
- **Lezen** gaat in een eigen `ProjectTranscript`; Vox' eigen gesprek loopt gewoon door. Een nieuwe vraag (spraak, flow) brengt het venster terug naar Vox. Lange gesprekken openen met de laatste 300 regels.
- **Verdergaan** gebeurt in een kopie: het bestand gaat onder een nieuw id naar de map van het Vox-account, de eerste vraag start met `--resume <kopie> --fork-session`, en daarna wordt de kopie verwijderd.
  - Zonder die optie weigert de CLI een gesprek van een andere organisatie, omdat de geschiedenis dan naar die organisatie gaat en beheerders die mogelijk kunnen lezen. Daarom vraagt Vox het **elke keer** en noemt het account; "Nee" is de standaard. Die vraag niet weghalen.
  - Getest met een nepgesprek van de standaardlogin naar `account-1`: geschiedenis aanwezig, tweede vraag gaat verder in hetzelfde gesprek, origineel ongewijzigd.

## 18. Rijkere antwoorden: opmaak, bestandenkaart en keuzeknoppen (22-12-2026)

- **Opmaak:** antwoorden van Claude staan met koppen, lijsten, vet, code, tabellen en links in het chatvenster (`Markdown` in Core, `MarkdownView` in de app). De tekst blijft over alinea's heen te selecteren. Een link naar een bestand toont het in Verkenner en opent het nooit zelf; netwerkpaden worden geen link. De balk van Vox en de stem krijgen de tekst zonder opmaak, en de stem leest van een lang antwoord alleen het begin en de vraag.
- **Bestandenkaart per beurt** (`ProjectEntryKind.Files`): aantal bestanden, + en −, "A" voor nieuw, een balkje, "Toon N meer" en "Bekijk wijzigingen" (de diffs klappen in de kaart open). Alleen Claude's eigen bewerkingen (Edit/Write) tellen mee, niet wat een opdracht als `sed` of git verandert.
- **Ongedaan maken** (`FileUndo`) past Claude's eigen patches omgekeerd toe, na een bevestiging. Elke regel wordt eerst vergeleken: zijn die regels daarna gewijzigd, dan blijft het bestand zoals het is en zegt Vox dat. Regeleinden en BOM blijven gelijk; een nieuw bestand gaat naar de prullenbak. Claude hoort het bij de volgende vraag.
  - De CLI toont tabs in een patch als twee spaties. Daarom gaat het terugzetten daar via de vervangen tekst zelf, met de patch alleen als controle op de plek.
- **Keuzeknoppen** (`NextStep`): Claude sluit een antwoord met een vraag af met een ```` ```vox-next ```` JSON-blok (samenvatting, vraag, antwoorden). Vox haalt dat uit de tekst en toont het boven het invoerveld; Ctrl+Enter geeft het eerste antwoord. Een klik gaat als gewone vraag naar Claude. In gesprekken uit de Claude Code-app wordt `wrap_up` hetzelfde getoond.
- **Modellen:** Opus 5.6 en Sonnet 5.6 staan in de lijst; Opus 5.6 is de standaard voor nieuwe instellingen. Een al gekozen model verandert niet.
- **Getest:** 448 unit-tests groen; live met Haiku 5.5 (3x) en Opus 5.6 (1x): vraag met knoppen, kaart, en alle bestanden tot op de byte terug (tabs, CRLF, geen regeleinde aan het eind). Het venster is offscreen gerenderd en bekeken.

## 19. Auto-modus (22-12-2026)

- Instelling `ProjectAutoMode` (standaard uit): onder in het chatvenster en in de instellingen. Wisselen start de CLI bij de volgende vraag opnieuw in hetzelfde gesprek.
- Aan: de CLI draait met `--permission-mode auto`. Een automatische controle van Claude Code beoordeelt opdrachten in plaats van de gebruiker. Dat is geen garantie.
- **Vraagt altijd nog** (`ClaudeProject.AutoAskRules`, gaan vóór die controle): git push, gh pr/issue/release/repo, pakketten publiceren, docker push, scp/sftp; `rm -r`, `git reset --hard`, `git clean`, `git restore` en dergelijke; en Claude's eigen instellingenbestanden. Eén los bestand verwijderen (`rm a.txt`) en een gewone branchwissel beoordeelt de controle.
- **Blijft geweigerd:** schrijven in `.git`, en voor Vox zelf publiceren of de draaiende Vox stoppen.
- **Schermbediening is niet veranderd:** de popup voor versturen, opslaan, verwijderen en kopen (`ConfirmGate`) staat hier los van, net als de vraag bij het verdergaan met een Claude Code-gesprek. Een `hard_deny`-regel verbiedt Claude om via een eigen script andere apps te bedienen en zo die popup te omzeilen.
- **Niet beschikbaar** (door een beheerder uitgezet, of het model kan het niet): de CLI meldt bij de start dan toch "auto". Vox vraagt het daarom met `set_permission_mode` en start zo nodig opnieuw met de gewone regels, met een melding in het gesprek.
- **Getest:** 456 unit-tests groen. Live met Haiku 5.5 en Opus 5.6 in wegwerpmappen: gewone opdrachten zonder popup, rm -rf, git push en `.claude/settings.json` met popup, en de terugval bij een uitgezette auto-modus. De `hard_deny`-regel zelf is niet geraakt: Opus voerde het script uit zichzelf niet uit.

## 20. Leesbaarheid en transparantie van het chatvenster (22-12-2026)

- **Tekst groter en ruimer:** gesprek 14,5 (was 13) met meer regelafstand; stappen 13,5; code in Consolas. De maten staan bovenin `ProjectChatWindow` (`TextSize`, `StepSize`, `SmallSize`, `CodeSize`). Flows en gesprekkenlijst groeien één punt mee.
- **Rustiger:** stappen en denkstappen zijn regels in plaats van blokken (`QuietExpander` in `App.xaml`). De gesprekstitel loopt niet meer onder de knoppen door.
- **Transparantie** (`ProjectChatTransparency`, 0 tot 80%, standaard 5%): knop onder in het chatvenster, met direct resultaat, en in de instellingen bij AI-modellen. Alleen de achtergrond wordt doorzichtig. Kaarten zijn lichte of donkere sluiers en gaan dus mee; een nieuwe kaart geen dichte kleur geven. Nooit 100%: dan vallen klikken door het venster heen.
- **Getest:** 461 unit-tests groen; vensters offscreen gerenderd en bekeken, ook bij 60%.

## 21. Stappen inklappen na een antwoord (23-12-2026)

- **Gedrag:** terwijl Claude werkt zijn alle stappen zichtbaar. Zegt hij iets, of stopt de beurt, dan klappen de stappen erboven in tot één regel, zoals "2 opdrachten en 3 acties uitgevoerd · 1 mislukt". Klikken toont ze weer. Bewaarde gesprekken en die uit Claude Code openen ingeklapt.
- **Wat meegaat:** stappen, denkstappen en het antwoord op een toestemmingsvraag (`ProjectEntry.AboutStep`). Fouten, "Onderbroken", samenvattingen en de kaart met gewijzigde bestanden blijven staan. Alleen denkstappen zonder stap blijven losse regels.
- **Waar:** telling en tekst in `ProjectSteps` (Vox.Core), het venster in `ProjectChatWindow.Steps.cs`. De inhoud van een ingeklapte groep wordt pas gemaakt bij het openen, wat lange gesprekken sneller maakt.
- **Teruggescrold en een stap open:** dan blijft die groep open, zodat de tekst niet onder je ogen verdwijnt.
- **Getest:** 490 unit-tests groen; 18 controles op het echte venster met een verzonnen gesprek, en de beelden bekeken.

## 22. Muis alleen bij computerbesturing, en een schermtest aanbieden (23-12-2026)

- **Muis:** een duidelijke muisbeweging stopt Vox alleen nog als het de computer bedient (klikken, typen, tekenen, van venster wisselen). Kijken, wachten en onthouden tellen niet mee. Gaat Claude verder met eigen werk (code, een build), dan is de muis direct weer van de gebruiker. Tussen twee schermstappen in een project let de muis nog hooguit 15 seconden op (was 30). Regels in `ScreenControl` (Vox.Core).
- **Schermtest:** na een zichtbare wijziging vraagt Claude met knoppen of hij die via computerbesturing moet testen, en raakt het scherm tot het ja niet aan. Zonder vraag gaat het door als de gebruiker zelf om een schermtest vraagt, en bij flows. Geen aanbod als er niets zichtbaars veranderde, of als computerbesturing uit staat. Tekst in `ClaudeProject.ScreenTestGuide`.
- **Getest:** 503 unit-tests groen; 14 controles op de echte sessie met een nepmodel; zes korte gesprekken met Sonnet 5.6 en Opus 5.6 met nagemaakte schermfuncties.

## 23. Berichtknoppen, terugspoelen en schermafbeeldingen (24-12-2026)

- **Knoppen onder een bericht**, zichtbaar met de muis erop: kopiëren (vraag en antwoord), en bij een eigen vraag bewerken en terugspoelen (`ProjectChatWindow.Messages.cs`). Niet bij gesprekken uit Claude Code (alleen lezen) en geen bewerken bij flows.
- **Terugspoelen** (`ConversationRewind`): Vox geeft elke vraag een eigen `uuid` mee, die de CLI in het gespreksbestand bewaart. Vox kopieert het bestand tot vlak vóór die vraag onder een nieuw id en gaat daarin verder. Het oude gesprek blijft in de lijst met "vóór terugspoelen". Bewerken is terugspoelen en de nieuwe tekst sturen.
- **Bestanden** gaan alleen terug als de gebruiker dat aanvinkt, met `FileUndo` (§18): alleen Edit en Write, en niet als dezelfde regels daarna zijn gewijzigd. Wat blijft staan hoort Claude bij de volgende vraag.
- **Schermafbeeldingen:** het chatvenster staat nu op gewone schermafbeeldingen, en dus ook bij schermdelen. `CaptureShield` verbergt het alleen terwijl Vox zelf opneemt, tot 0,3 s daarna. De balk en de bevestigingspopup blijven altijd verborgen.
- **Getest:** eigen testvenster: 0 van 50 keer op een opname van Vox, 25 van 25 keer op een gewone. Live met Haiku 5.5: bewerkte vraag kent alleen wat ervoor kwam, bestand terug, oude gesprek heel.

## 24. Project kiezen in het chatvenster, gesprekken links en flows rechts (24-12-2026)

- **Chatvenster is het project:** de knop in de balk opent het venster, en daar kies je de map. Dicht = Vox zit in geen project (`ProjectModeActive` vraagt `ProjectChatVisible`); de map blijft onthouden voor de volgende keer. Sluiten terwijl Claude werkt vraagt eerst en stopt hem dan; minimaliseren laat hem doorwerken (`VoxSession.SetProjectOpenAsync`).
- **Links Gesprekken** (`ProjectConversationsPanel`): dit project, "Uit Claude Code", en de gesprekken van Vox in andere recente projecten. Een gesprek uit een ander project kiezen wisselt ook van project. **Rechts Flows.** Het venster groeit aan de kant van het paneel, zodat de chat blijft staan.
- **Instellingen:** de mapkeuze en "Chatvenster tonen" zijn daar weg.
- **Getest:** 512 unit-tests groen; het echte venster met een verzonnen gesprek en met Haiku 5.5, en de beelden bekeken.

## 25. Berichten van Vox zelf als één regel (24-12-2026)

- **Probleem:** de "[Controle door Vox]" na schermbediening stond na het opnieuw inlezen van een gesprek als vraag van de gebruiker in het chatvenster, met "Klopt." als antwoord. Ook verdween daardoor Claude's open vraag met knoppen.
- **Nu** (`VoxMessages`, `ProjectTranscript.VoxSaid`): één grijze regel "Scherm nog een keer gecontroleerd: alles in orde", live en uit het bestand gelijk. De open vraag blijft staan. Doet Claude na de controle nog iets of zegt hij meer dan een instemming, dan is dat gewoon te zien. Een antwoord op de bevestigingspopup wordt "Bevestigd en uitgevoerd: …".
- **Getest:** 527 unit-tests groen; het echte venster met een verzonnen gesprek bekeken.

## 26. Claude maakt en test zelf een flow bij een wijziging (24-12-2026)

- **Aanbod:** na een wijziging waar een gebruiker iets mee doet (knop, formulier, pagina, proces) vraagt Claude in één vraag: "Ja, maak en test de flow", "Alleen testen" of "Nu niet". Veranderde alleen het uiterlijk, dan biedt hij alleen de schermtest aan (§22). Past er al een flow, dan biedt hij aan die te doorlopen.
- **Na het ja:** Claude bewaart een happy flow, en een unhappy flow als er iets fout kan gaan, doorloopt ze op het scherm, legt de uitslag vast en vraagt bij een fout of hij die moet oplossen. Een stap aanpassen om een fout te laten slagen mag niet.
- **Hoe** (`FlowTools`): `list_flows`, `save_flow` en `flow_result`, alleen in een project met computerbesturing. Een flow met dezelfde naam wordt alleen vervangen met `replace`. Ze tellen niet als schermbediening. Flows die de gebruiker zelf start (§13) houdt het paneel bij, zoals voorheen.
- **Getest:** 532 unit-tests groen. Live met een nagemaakt scherm: Sonnet 5.6 en Opus 5.6 boden de flow aan en maakten er twee. Opus doorliep beide en meldde de ingebouwde fout als mislukt. Sonnet maakte er één af: het nagemaakte scherm week af van zijn code, en dat meldde hij. Bij een kleurwijziging kwam alleen het testaanbod. Nog niet getest met een echte app op het scherm.

## 27. Citeren, en eerst vragen vóór computerbesturing (24-12-2026)

- **Citeren** (`ProjectChatWindow.Quote.cs`, `QuotedText`): geselecteerde tekst in een vraag, antwoord, denkstap of codeblok krijgt een knop "Citeren". Die zet de tekst met "> " ervoor in het invoerveld, achter wat er al stond. In het verstuurde bericht staat het als citaat met een streep ervoor. De knop ligt in het venster zelf, niet in een eigen popup, zodat het verbergen voor opnamen en het doorklikken ook daarvoor gelden.
- **Eerst vragen** (`ScreenPermission`, `VoxSession.AskToTakeOverAsync`): in een project vraagt Vox "Mag Vox de computer besturen?" vlak voor de eerste schermstap na Claudes eigen werk, dus na elke bestandswijziging, of als een opdracht of build langer dan 20 s na de vraag van de gebruiker duurt. Eén ja geldt voor de hele test, met korte opdrachten ertussen. Wijzigt Claude daarna weer een bestand, of werkt hij langer dan een minuut zelf verder, dan komt er een nieuwe vraag. Een directe opdracht ("klik op Opslaan") krijgt geen vraag. Kijken en wachten ook niet.
- **Alleen met de muis te beantwoorden:** Enter en Esc tellen hier niet, want de gebruiker zit dan vaak ergens anders te typen. De vraag komt ook in de auto-modus en als "belangrijke stappen bevestigen" uit staat. Na "Nu niet" of vijf minuten zonder antwoord raakt Claude het scherm in die opdracht niet meer aan.
- **Muis:** zolang Vox het nog moet vragen, en 1,5 s na het ja, stopt een muisbeweging niets.
- **Ook opgelost:** de CLI gaf een functie van Vox na 60 s op (gemeten), terwijl de bevestigingspopup twee minuten open blijft. Een later ja werd dan uitgevoerd zonder dat Claude het wist. `VoxMcpServer` geeft nu een eigen tijdslimiet mee.
- **Grens:** een app die Claude met een opdracht start, opent zijn venster al vóór de vraag.
- **Getest:** 552 unit-tests groen; 13 controles op citeren in het echte venster en 16 op de echte sessie met een nepmodel (vraag, ja, nee, muis, noodstop), en de beelden bekeken. Live met Sonnet 5.6: na een geweigerde stap raakte Claude het scherm niet meer aan, meldde wat niet getest was en bood het later aan. Nog niet getest met een echte app op het scherm.

## 28. Afbeeldingen bij een bericht (29-12-2026)

- **Toevoegen:** Ctrl+V in het invoerveld (schermafbeelding, of een afbeelding uit de Verkenner), slepen naar het venster, of de knop met het plaatje. De afbeeldingen staan klein boven het invoerveld, met een kruisje. Alleen een afbeelding versturen kan ook, en tijdens het werk. Hoogstens 10 per bericht.
- **In het gesprek:** boven de tekst in het bericht; klikken toont hem groot (sluit met een klik, Esc, of zodra Vox iets bedient). Bij bewerken en terugspoelen komen ze mee terug. Ook in gesprekken uit Claude Code zijn ze te zien.
- **Tekst gaat voor:** een gekopieerd stuk uit Word of Excel heeft ook een plaatje van zichzelf; dan wordt de tekst geplakt.
- **Hoe** (`AttachedImage`, `Pictures`, `ImageTray`, `ProjectChatWindow.Images.cs`): hoogstens 2000 pixels breed of hoog, PNG tot 1 MB en anders JPEG, opnieuw opgeslagen zonder gegevens van de camera (zoals de plaats). Vox stuurt zelf ook een schermbeeld mee; een regel vóór de afbeeldingen van de gebruiker houdt die twee uit elkaar, voor Claude en bij het opnieuw inlezen.
- **Lukt versturen niet,** dan staan tekst en afbeeldingen weer klaar in het invoerveld.
- **Bericht tijdens het werk:** de CLI bewaart dat anders (`queued_command`), waardoor het na opnieuw openen ontbrak, ook gewone tekst. `ProjectTranscript` leest het nu mee, op zijn plek binnen de beurt. Meldingen van achtergrondtaken en andere agents niet. Terugspoelen naar zo'n bericht kan niet.
- **Getest:** 559 unit-tests groen; 22 controles in het echte venster met een eigen, afgeschermd klembord, en de beelden bekeken. Live met Haiku 5.5: afbeelding met tekst, zonder tekst en tijdens het werk.

## 29. Planner: een plan dat Claude afstreept en jij aanpast (30-12-2026)

- **Wanneer:** vraagt de gebruiker om een plan, dan maakt Claude het, voert niets uit en vraagt of hij mag beginnen. Bij werk van drie of meer echte stappen maakt hij eerst het plan en begint dan meteen. Niet bij een vraag, een kleine wijziging of een testflow.
- **Paneel** (`ProjectPlanPanel`, knop Plan naast Flows, met de voortgang erop): per stap te doen, bezig, klaar, overgeslagen (door Claude, met reden) of geannuleerd (door de gebruiker). De gebruiker kan altijd afvinken, aanpassen, toevoegen, verplaatsen, annuleren, terugzetten en verwijderen, één stap laten doen, zelf een plan invullen en terug naar een eerder plan. Is het scherm te smal voor alle panelen, dan klapt een ander in.
- **De gebruiker gaat voor:** Claude kan een geannuleerde stap niet uitvoeren, wijzigen of terugzetten; `PlanTools` weigert dat. Een plan dat niet af is, vervangt hij alleen als daarom gevraagd is; het oude blijft bewaard.
- **Doorgeven** (`PlanSync`): vergelijkt het plan met wat Claude het laatst zag. Werkt hij, dan krijgt hij wijzigingen na anderhalve seconde als bericht in de lopende beurt, of eerder in het antwoord op een planfunctie. Staat hij stil, dan gaan ze mee met de volgende vraag. In een nieuw gesprek en na samenvatten krijgt hij het lopende plan opnieuw.
- **Opslag** (`ProjectPlans`): één bestand per project in `%APPDATA%\Vox\plans`, buiten de projectmap. Sinds §30 hoort een plan bij een gesprek.
- **Functies:** `make_plan`, `plan_step`, `change_plan`, `show_plan`. Alleen in een project, ook zonder computerbesturing; ze tellen niet als schermbediening.
- **Getest:** 569 unit-tests groen; 24 controles in het echte venster en de beelden bekeken. Live met Haiku 5.5: plan gevraagd en niets uitgevoerd; een stap vooraf en een stap tijdens een lange opdracht geannuleerd, allebei niet gedaan; een stap die tijdens het werk erbij kwam wel. Niet getest: het inklappen op een smal scherm.

## 30. Plan per gesprek, en leesbare planmenu's (30-12-2026)

- **Per gesprek** (`PlanPlace`, `ProjectPlans`): elk gesprek heeft zijn eigen plan en eerdere plannen (hoogstens 20). Een nieuw gesprek begint zonder plan. Krijgt een gesprek van de CLI een (andere) id, dan verhuist het plan mee.
- **Terugspoelen:** het gesprek dat verdergaat, krijgt een kopie van het plan als dat toen al bestond. Gaan de bestanden mee terug, dan staan de stappen die daarna klaar waren weer open. Het oude gesprek houdt zijn eigen plan.
- **Plannen zonder gesprek:** die van 0.4.0 (per project bewaard), en een plan in een nieuw gesprek dat nooit begon. Ze staan bij de klokknop en gaan met een klik naar het open gesprek.
- **Een gesprek uit Claude Code** dat je alleen leest, toont geen plan.
- **Menu's:** een menu neemt het lettertype van zijn knop over, en het pictogramlettertype heeft geen letters. De planmenu's zetten nu hun eigen lettertype.
- **Getest:** 575 unit-tests groen; het echte venster en de menu's bekeken. Live met Haiku 5.5: twee gesprekken met elk hun eigen stand, wisselen, en terugspoelen tot na en tot vóór het plan.

## 31. Vragen bij onderbreken, en een schermbeeld in het antwoord (30-12-2026)

- **Onderbreken:** beweegt de gebruiker duidelijk de muis terwijl Vox de computer bedient, dan staat Vox meteen stil en vraagt een popup "Weet je zeker dat je wilt onderbreken?" met "Ja, onderbreek" en "Nee, ga verder". Alleen met de knoppen te beantwoorden (of met de stem bij Gemini; "stop" is dan ja). Geen antwoord binnen twee minuten: Vox stopt. De noodstop stopt nog steeds direct.
- **Stilstaan** (`InputPause`): alle muis- en toetsinvoer van Vox gaat door één slot, ook midden in typen, en geen enkele functie begint zolang de vraag open staat. Ook opdrachten van Claude waarvoor Vox toestemming geeft, wachten. Een ingedrukte knop of toets wordt losgelaten. Tijdslimieten lopen niet door. Een bestand lezen of wijzigen dat Claude op dat moment zelf doet, kan nog wel aflopen.
- **Verder:** de stap gaat door waar hij was. Klikte, scrolde of typte de gebruiker intussen buiten Vox, of staat er een ander venster vooraan, dan mislukt de stap en kijkt het model eerst opnieuw. Slepen of tekenen wordt niet halverwege opgepakt, maar opnieuw gedaan. Na "ga verder" telt de muis 1,5 s niet.
- **Schermbeeld:** na een zichtbare wijziging maakt Claude een beeld met `save_screenshot` en zet het in zijn antwoord. Zonder te vragen, want het gebruikt muis en toetsenbord niet: een venster tekent zichzelf (`WindowPicture`, ook achter andere vensters), een pagina op localhost of een html-bestand in het project opent in een onzichtbare Edge of Chrome met een eigen leeg profiel. Een pagina achter een inlog of iets wat pas na een klik verschijnt, staat er dus niet op; dat hoort bij de test op het scherm.
- **Tonen** (`MarkdownView`, `ProjectShots`): het beeld staat in het antwoord met de omschrijving eronder; een klik toont het groot. Afbeeldingen uit het project zelf worden ook getoond, afbeeldingen van internet of van elders op de computer niet. De beelden staan in `%APPDATA%\Vox\screenshots`, buiten het project, hoogstens 300 per project.
- **Getest:** 617 unit-tests groen; 30 controles op de echte sessie, de popup en het chatvenster met een nepmodel, en de beelden bekeken. Live met Haiku 5.5: een webpagina en een WPF-app, allebei zonder dat er om een beeld gevraagd was.

## 32. Minder wachten tijdens computerbesturing (30-12-2026)

- **Gemeten** in de logs van 17 t/m 30 december: in 371 van de 590 keer `wait` veranderde er niets meer, telkens ruim 2 s. In 338 daarvan was het scherm al veranderd vóór het wachten begon; `wait` begon zijn vergelijking te laat.
- **Meekijken vanaf de stap** (`ScreenWatch`): vlak vóór elke klik of toets onthoudt Vox een klein beeld van het venster (480 pixels, alleen lokaal vergeleken en meteen weg). `wait` telt vanaf die stap: is er al iets veranderd en is het 0,7 s rustig, dan is hij klaar. Twee keer achter elkaar wachten zonder stap ertussen is bedoeld voor iets traags en begint wel opnieuw.
- **Schermbeeld na een stap:** niet meer na een vaste tijd, maar zodra het scherm 0,2 s rustig is, hoogstens 1,5 s. Verandert er niets en laadt er niets, dan net zo snel als eerst. Blijft een venster bewegen (een video), dan na twee keer hoogstens 0,5 s.
- **Laadsignalen** (`LoadingSigns`): de bezig-aanwijzer, een venster dat niet reageert, en in Edge en Chrome de herlaadknop. De naam daarvan blijft gelijk; de beschrijving (`FullDescription`) wordt "Stop" zolang de pagina laadt. Een signaal houdt Vox hoogstens 3 s op, want sommige pagina's blijven altijd laden. Firefox is niet getest.
- **`wait_for`** geeft na 2,5 s op (was 5 s) als Vox in dat venster geen tekst kan lezen; kan dat wel, dan blijft het 5 s. Een programma waarvan het venster anders heet dan getypt, geldt niet meer een minuut lang als "aan het starten".
- **Computer Use van Gemini** wacht op dezelfde manier.
- **Niet gekozen:** kleine beelden naar het model sturen om te vragen of iets geladen is. Een ronde langs het model duurt langer dan het wachten zelf en kost tokens.
- **Getest:** 640 unit-tests groen; laadsignalen en leesbare tekst met echte vensters van Edge en Chrome op een eigen bureaublad. Eén blik op het scherm kost ongeveer 23 ms. Nog niet gemeten in een echte taak.

## 33. Terug in de zijpanelen, en bijwerken vanuit de instellingen (30-12-2026)

- **Terugknop:** in de vaste kop van het flowspaneel zolang een flow open staat, en in het planpaneel bij een nieuw plan naast een bestaand plan. Is de flow gewijzigd, dan vraagt Vox of hij moet opslaan; "Annuleren" onderaan gooit wijzigingen weg zoals eerst. De inklap-pijltjes wijzen nu de andere kant op.
- **Instellingen > Updates** (`VoxUpdates`): vraagt bij het openen van de pagina de nieuwste release op bij GitHub en toont wat er nieuw is. Vox controleert nooit uit zichzelf en stuurt niets over de gebruiker mee.
- **Bijwerken:** de installer moet van dit project op GitHub komen en precies overeenkomen met de sha256 die GitHub erbij geeft; dat wordt vlak voor het starten nog eens gecontroleerd. De installer is niet ondertekend, dus wie het GitHub-account overneemt, kan ook een update plaatsen.
- **Geïnstalleerde Vox:** stil bijwerken en vanzelf weer starten. De installer (`/VOXUPDATE=1` in `Vox.iss`) wacht tot Vox gesloten is; lukt het niet, dan meldt hij dat en start hij de oude versie weer.
- **Losse kopie** (zoals de map `publish`): kan zichzelf niet vervangen; daar start de gewone installer.
- **0.5.0 en ouder** hebben deze pagina niet: de eerstvolgende versie moet nog met de hand geïnstalleerd worden.
- **Getest:** 659 unit-tests groen; de panelen en de pagina in het echte venster, met een nagemaakte GitHub en één echte versiecontrole. Het stil bijwerken met een nagemaakt programma en dezelfde installerscript: traag afsluiten en een bestand dat bezet blijft. Nog niet getest met de echte installer.
