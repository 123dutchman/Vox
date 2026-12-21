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

### Fase 3: toestemming via Vox

- `control_request` → `ClaudePermissions.Decide` → toestaan, weigeren of `ConfirmGate.Ask` (popup, Enter/Esc, met Gemini ook ja/nee).
- Geen antwoord binnen de bestaande `AnswerTimeout`: geweigerd, met de reden terug naar Claude.
- `control_cancel_request` van de CLI (bijv. na een onderbreking): de openstaande popup sluit zonder antwoord.
- Wordt iets geweigerd, dan meldt Vox dat in de overlay en krijgt Claude te horen dat het niet mocht.

### Fase 4: overlay, spraak en stoppen

- Ingebouwde tool-aanroepen worden actieregels met ✓/✗, net als de Vox-functies. Bij "debugberichten tonen" komen ze ook in de geschiedenis.
- **Spraak:** lange taken praten niet door. Tussentekst verschijnt alleen als tekst; alleen het slotantwoord wordt voorgelezen. Duurt een beurt langer dan 30 seconden, dan toont de balk "Claude werkt aan je project (2 min, 14 stappen)".
- **Stoppen:** de noodstop en "stop" zeggen sturen een `interrupt` naar de CLI. Het gesprek blijft bestaan en je kunt meteen bijsturen. Pas als de CLI niet reageert, wordt het proces gestopt.
- Typen tijdens een lopende beurt wordt bijsturen: het bericht gaat direct naar de CLI, die het na de huidige stap leest.

### Fase 5: testen met computerbesturing

- Projectuitleg (§6) over hoe Claude de app test.
- **Alleen eigen testvensters** (`ProjectTestOwnWindowsOnly`, standaard aan): klikken, typen en `click_element` mogen alleen in vensters van processen die vanuit de projectmap zijn gestart (pad van de exe onder de projectmap, of een kindproces van de CLI). Een ander venster in beeld: Vox weigert en zegt waarom. Dit komt bij `PointerGuard`/`ToolExecutor`, zodat Claude er niet omheen kan praten.
- Na de test sluit Claude de app die hij zelf startte. Vox ruimt bij het einde van het gesprek ook achtergebleven processen op die de CLI startte, en alleen die.
- **De Vox-map zelf als project:** Vox herkent dat. Claude mag dan bouwen naar `bin`, maar niet naar `publish` of `release`. De draaiende Vox wordt nooit vervangen of gestopt. Een test-Vox start met een eigen instellingenmap zodat hij jouw instellingen niet raakt.

### Fase 6: testen en proef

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
