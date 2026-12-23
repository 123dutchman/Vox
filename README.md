# Vox

Praat of typ tegen je pc; Vox gebruikt Gemini Live om te luisteren en te antwoorden. Zie [PLAN.md](PLAN.md) voor het volledige ontwerp.

**Stand:** fase 0–6 zijn gebouwd en getest met een echte API-key: spraak- en tekstlus, overlay, computerbediening, het scherm zien, klikken, invullen en tekenen via UI Automation, snel uitvoeren van taken in meerdere stappen, en een Computer Use-subagent voor lastige taken op de achtergrond.

## Installeren

Download `Vox-<versie>-setup.exe` bij [Releases](https://github.com/123dutchman/Vox/releases) en start het. De installer heeft geen beheerdersrechten nodig: Vox komt in je eigen gebruikersmap (`%LOCALAPPDATA%\Programs\Vox`), met een snelkoppeling in het Startmenu en desgewenst op het bureaublad. Windows 10 (19041) of nieuwer, 64-bit; .NET hoeft niet apart geïnstalleerd te worden.

Zelf de installer bouwen: zie de opdrachten bovenaan `installer/Vox.iss` (Inno Setup 6).

## Starten

Vereist: Windows 10/11 x64 en de .NET 10 SDK.

```powershell
dotnet run --project src/Vox.App
```

Bij de eerste start opent een setup-wizard. Die loopt in zes korte stappen langs:

1. **AI-service:** Gemini (API-sleutel), Claude (Claude-CLI of API-sleutel) of ChatGPT (Codex-CLI).
2. **Verbinden:** de sleutel testen of inloggen. Ontbreekt een CLI, dan kan Vox hem installeren met de officiële opdracht van Anthropic of OpenAI. Bij Gemini kies je ook wie de computer bedient.
3. **Praten en typen:** handsfree, een toets ingedrukt houden of alleen typen, met een microfoontest.
4. **Zien en bedienen:** wanneer Vox je scherm ziet en wanneer het eerst om bevestiging vraagt.
5. **Sneltoetsen:** ook starten met Windows en de plek van de balk.
6. **Klaar:** een overzicht van je keuzes.

Er wordt pas iets opgeslagen bij de laatste knop. De wizard later nog eens doorlopen kan via Instellingen → Algemeen → *Setup opnieuw doorlopen*. Sleutels worden versleuteld opgeslagen voor jouw Windows-account (DPAPI). Een omgevingsvariabele `GEMINI_API_KEY` heeft voorrang op de opgeslagen Gemini-sleutel.

Een losse `.exe` maken:

```powershell
dotnet publish src/Vox.App -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

## Gebruik

| Wat | Hoe |
|---|---|
| Typen | `Ctrl+Space`, of klik in de balk bovenin. Enter verstuurt, Esc sluit, ↑ haalt eerdere opdrachten terug. |
| Luisteren aan/uit | Klik op de microfoon, of `Ctrl+Alt+Space` |
| Push-to-talk | Kies *PTT* via het pijltje naast de microfoon; houd `Ctrl+Alt+Space` of de microfoonknop ingedrukt |
| Microfoon helemaal uit | Kies *Uit* (alleen typen) |
| Antwoord als tekst/spraak | Knop met 🔊 Aa: spraak en tekst, alleen tekst (stil) of alleen spraak |
| Noodstop | `Ctrl+Alt+Esc` of de rode knop |
| Instellingen, logs, afsluiten | Knop ⋯ in de balk, of het pictogram in het systeemvak |

Sneltoetsen zijn aan te passen in de instellingen. Let op: `Ctrl+Space` werkt dan niet meer in andere programma's (bijvoorbeeld IntelliSense in Visual Studio).

## Wat Vox op de computer kan (fase 2)

| Tool | Voorbeeld |
|---|---|
| `open_app` | "Open Spotify", "start Kladblok". Werkt met de Nederlandse en Engelse namen uit het Startmenu. |
| `open_url` | "Ga naar nu.nl", "zoek het weer in Utrecht" (zoek-URL) |
| `focus_window` / `list_windows` | "Ga naar Outlook", "welke vensters staan open?" |
| `type_text` | "Typ: tot morgen!" (typt in het actieve venster) |
| `press_key` / `hotkey` | "Druk op enter", "nieuw tabblad", "zet het volume hoger" |
| `wait` | Wachten tot iets geladen is |

Acties staan in de overlay (▸ bezig, ✓ gelukt, ✗ mislukt) en in de geschiedenis. Ze draaien altijd één voor één, in de volgorde die het model kiest. De noodstop (`Ctrl+Alt+Esc`) breekt lopende acties direct af. Computerbediening kun je uitzetten in de instellingen.

**Beveiligingen:**
- Vox typt niet in klassieke wachtwoordvelden.
- Ctrl+Alt+Delete kan Vox niet indrukken.
- `open_url` accepteert alleen http-, https- en mailto-adressen.
- Vox typt niet in zijn eigen overlay.
- Vox wacht tot jij Ctrl, Alt, Shift en Win hebt losgelaten voordat het typt of klikt.
- Als je pc vergrendeld is, meldt Vox dat het niets kan bedienen.
- **Alleen reageren op opdrachten (standaard aan):** praat je met een collega, dan blijft Vox stil. Het reageert alleen op een opdracht of vraag die voor Vox bedoeld is ("open Outlook", "Vox, zoek het weer op"). Wat het negeert, verdwijnt meteen uit de balk. Uit te zetten in de instellingen.
- **Schermbeeld van het actieve venster:** Vox ziet alleen het venster waarin je werkt, scherper dan je hele scherm, en rekent coördinaten binnen dat venster. Klikken, slepen en tekenen buiten dat venster weigert Vox, zodat een misser nooit in een andere app terechtkomt. Een maximaal venster of het bureaublad wordt als heel scherm getoond.
- **Alleen klikken en typen (standaard):** Vox bedient de pc zoals jij, met echte muisklikken en toetsen. Een programma opent het via Start (Windows-toets, naam typen, Enter) en wacht tot het venster er is. Een website opent het via een nieuw tabblad en de adresbalk; een video spoelt het door met de voortgangsbalk of de YouTube-toetsen.
- **Snelle commando's (instelling):** zet je dit aan, dan mag Vox programma's, websites en vensters ook direct openen. Dat is sneller.
  - Noem je een browser ("open YouTube in Chrome"), dan opent het adres daarin; anders in de browser die al actief is, of je standaardbrowser.
  - "Spoel door naar 5 minuten" springt dan via het adres naar dat tijdstip (YouTube, Vimeo, videobestanden).
- **Opzoeken op internet (standaard aan):** Vox heeft geen ingebouwde kennis van specifieke programma's zoals Photoshop. Weet het model niet zeker hoe iets werkt (een sneltoets, waar een menu of instelling zit), dan zoekt het dat zelf op: Gemini met Google Search, ChatGPT met de zoekfunctie van OpenAI, Claude met die van Anthropic. Alleen de zoekvraag gaat naar buiten, geen schermbeeld. Vraag je zelf iets op te zoeken ("zoek het weer op"), dan doet Vox dat gewoon in de browser op je scherm. Uit te zetten in de instellingen (sectie AI).

**Let op:** Windows weigert invoer naar programma's die als administrator draaien, tenzij Vox zelf ook als administrator draait.

### Eigen instructies

In de instellingen (tabblad *Eigen instructies*) zet je vaste voorkeuren die Vox altijd volgt, bij elk model (Gemini, ChatGPT en Claude, ook bij achtergrondtaken). Bijvoorbeeld:

```
Open Azure-gerelateerde websites altijd in Edge.
Open WhatsApp, YouTube en Google Maps altijd in Google Chrome.
```

- Ze staan als laatste in de instructies van het model, dus ze gaan voor de standaardwerkwijze van Vox (zoals "open in de browser die al actief is"). Noem je in een opdracht zelf iets anders, dan geldt de opdracht.
- De veiligheidsregels blijven altijd gelden.
- Hooguit 4.000 tekens; ze gaan met elk gesprek mee.

### Bevestigen bij belangrijke acties

Voordat Vox iets verstuurt, opslaat, verwijdert, koopt of betaalt, verschijnt er midden op het scherm een popup met wat Vox wil doen (bijvoorbeeld *klikken op ‘Verzenden’ in Outlook*).

| Antwoord | Hoe |
|---|---|
| Bevestigen | **Enter** (waar je ook bent; de toets gaat niet naar het programma eronder), of de knop *Bevestigen* |
| Annuleren | **Esc**, of de knop *Annuleren* |
| Met Gemini | Zeg ook gewoon **"ja"** of **"nee"** ("doe maar", "laat maar") |

- Dit geldt voor alle modellen (Gemini, ChatGPT, Claude) en ook voor taken op de achtergrond. Vox controleert het zelf vlak voor de klik of toets, dus een model kan er niet omheen.
- Wat telt als belangrijk:
  - knoppen, links en menu-items met namen als *Verzenden*, *Send*, *Opslaan*, *Verwijderen*, *Prullenbak leegmaken*, *Kopen*, *Betalen* of *Bestelling plaatsen*;
  - de sneltoetsen Ctrl+S, Ctrl+Enter (in mail, webmail en chats), Alt+S en Ctrl+D (in Outlook);
  - Delete op een bestand of mail;
  - Enter in een chat (WhatsApp, Teams, Slack, Discord, Telegram, ook in de browser) of in een *Opslaan als*-venster.
- Bij typen of invullen met Enter typt Vox eerst de tekst en vraagt dan pas. Je ziet dus wat er verstuurd wordt.
- Na een "ja" vraagt Vox 15 seconden niet opnieuw voor dezelfde soort actie. Zo hoef je de "Weet je zeker...?" van het programma zelf niet nog eens te bevestigen.
- Geen antwoord binnen 2 minuten, de noodstop of Esc: de stap gebeurt niet, en het model krijgt te horen dat jij het geweigerd hebt.
- De popup staat niet op schermbeelden en pakt de focus niet af.
- Uit te zetten in de instellingen (tabblad *Bediening*).

### Uitvoeren terwijl je praat (Gemini)

Zeg je *"Open Paint, teken een huisje met een boom, sla het op in Afbeeldingen en deel het via Gmail"*, dan begint Vox al aan Paint terwijl je de rest nog zegt.

- Elke korte pauze (hooguit 0,4 s) sluit een stap af. Vox begint daar meteen aan en voert de volgende stappen daarna uit, in de volgorde waarin je ze zei.
- Doorpraten onderbreekt Vox dan niet meer. Zeg **"stop"** (of "hou op", "laat maar") om alles te stoppen; de noodstop werkt ook.
- Laat Vox het werk aan een ander model over (ChatGPT of Claude, of een achtergrondtaak), dan komen de stappen in een wachtrij: een nieuwe stap vervangt de lopende niet meer.
- Staat standaard aan. Uit te zetten in de instellingen (tabblad *Spraak en audio*, "Uitvoeren terwijl ik praat"). Alleen met Gemini als luisteraar: ChatGPT en Claude krijgen pas je hele zin.

## Scherm delen (fase 3)

Met de oog-knop in de balk kies je hoe Vox je scherm ziet:

| Modus | Wanneer Vox een schermbeeld stuurt |
|---|---|
| **Bij opdrachten** (standaard) | Als je begint te praten of te typen, en na elke actie |
| **Doorlopend** | Daarnaast elke seconde, maar alleen als er iets veranderd is |
| **Uit** | Nooit |

- **Welk scherm:** Vox deelt het scherm met het actieve venster. Je kunt in de instellingen kiezen voor altijd het hoofdscherm.
- **Beeldgrootte:** 1920 px aan de lange kant. Zo blijft normale tekst leesbaar, ook op een breed scherm.
- **Onzichtbaar:** de Vox-balk staat niet op de beelden.
- **Indicator:** het oog licht kort turquoise op als er een beeld naar Gemini gaat.
- **Privacy:** schermbeelden gaan naar Google (Gemini API). Zet scherm delen uit als er iets op je scherm staat dat niet gedeeld mag worden.
- **Klikken kan nog niet:** Vox bedient programma's voorlopig met het toetsenbord.

## Klikken en invullen (fase 4)

Vox leest de knoppen, links, menu's en invoervelden van het actieve venster via Windows UI Automation (dezelfde techniek als schermlezers).

| Tool | Wat het doet |
|---|---|
| `click_element` | Klikt op naam ("klik op Verzenden") of op nummer. Waar het kan zonder de muis te bewegen (Invoke, aan/uit-zetten, selecteren); anders met een echte muisklik. Ook rechtsklikken en dubbelklikken. |
| `set_text` | Vult een veld in ("zet 'Testbericht' bij Onderwerp"). Weigert wachtwoordvelden. |
| `get_ui_elements` | Genummerde lijst van wat er te klikken valt, plus een schermbeeld met dezelfde nummers in roze labels (Set-of-Marks). |
| `scroll` | Scrollt met het muiswiel in het venster of boven een lijst. |
| `click_at` | Klikt op een plek op het schermbeeld (0–1000), voor apps zonder toegankelijkheidsinformatie zoals games. |

| `draw_shape` | Tekent met de muis een lijn, rechthoek, vierkant, cirkel, ellips, driehoek, ster, hart of pijl, bijvoorbeeld in Paint. |
| `draw_path` | Tekent een eigen lijn door een reeks punten (letters, een huisje, een zon met stralen). |
| `drag` | Sleept van de ene plek naar de andere: een bestand naar een map, een schuifregelaar, of een vorm in Paint van hoek tot hoek. |

Tekenen en slepen werken met coördinaten op het schermbeeld, dus scherm delen moet aan staan. Na elke vorm krijgt Gemini een nieuw schermbeeld, zodat het een misser met Ctrl+Z kan herstellen.

Open menu's en keuzelijsten worden meegenomen.

**Lastige taken op de achtergrond (fase 6):** voor taken in apps of webapps waar Vox niets kan aanklikken (zoals een canvas of een afwijkende webapp), of als je erom vraagt ("doe dit als achtergrondtaak: …"), zet Vox een apart Gemini-model aan het werk. Dat model bedient de pc stap voor stap op basis van schermbeelden. Het duurt een paar seconden per stap, maar het werkt overal en leest kleine tekst nauwkeurig.
- Je kunt intussen gewoon met Vox praten; de voortgang zie je in de balk.
- Bij versturen, opslaan, kopen of verwijderen vraagt Vox eerst toestemming met de bevestigingspopup (Enter/Esc, of "ja"/"nee" met Gemini). Staat die uit, dan met Toestaan/Weigeren in de balk.
- "Stop" of de noodstop breekt de taak af.
- Het model is te kiezen in de instellingen. Scherm delen moet aan staan.

**Snelheid (fase 5):** Gemini stuurt de stappen van een opdracht in één keer. Vox voert ze na elkaar uit en wacht vanzelf op dialoogvensters en pagina's die nog openen. Mislukt er een stap, dan stopt Vox met de rest van dat plan. Een opdracht als "vul dit formulier in en klik op Verzenden" duurt zo ~2 s. Met `wait_for` wacht Vox op een venster of tekst die nog moet verschijnen. Na elke klik krijgt Gemini een nieuw schermbeeld, zodat het kan controleren of het gelukt is.

### Eerst kijken, dan doen

- Klikken op een plek, tekenen en slepen gebeurt alleen als Vox het scherm heeft gezien ná de laatste stap die het beeld veranderde (Enter, een sneltoets, typen, wachten, een klik). Anders voert Vox de stap niet uit en krijgt het model eerst het actuele schermbeeld.
- Staat er een ander venster vooraan dan op het laatste beeld (een programma dat net opent, een opstartscherm, een dialoogvenster of popup), dan worden ook toetsen en klikken tegengehouden tot het model gekeken heeft. Typen in het Startmenu mag wel.
- Opent er midden in een reeks stappen een dialoogvenster, dan stopt de reeks.
- Controle na afloop: ongeveer 1,5 s na de laatste actie kijkt Vox nog een keer. Is het scherm sindsdien veranderd (bijv. er kwam nog een bevestigingsvraag), dan krijgt het model dat beeld en moet het de opdracht afmaken of eerlijk zeggen wat niet lukte. Hooguit twee keer per opdracht.
- Programma's starten: Vox wacht tot de zoekresultaten van Start er zijn voordat het op Enter drukt, en daarna tot het echte venster van het programma klaar is (niet het zoekvak en niet het opstartscherm).

## Gemini, ChatGPT of Claude

In de instellingen (tabblad **AI-modellen**) kies je los:

- **Invoer** (spraak en tekst, met een schermbeeld): *Gemini Live* (snelst, praat terug), *ChatGPT* of *Claude* (alleen getypte opdrachten).
- **Besturing** (muis en toetsenbord): *Gemini*, *ChatGPT* of *Claude*.

| Invoer | Besturing | Wat er gebeurt |
|---|---|---|
| Gemini | Gemini | Gemini Live praat en bedient zelf; lastige taken gaan naar Gemini Computer Use. |
| Gemini | ChatGPT | Gemini Live praat (snel) en geeft elke actie als taak aan ChatGPT (nauwkeuriger, enkele seconden per stap). |
| ChatGPT | ChatGPT | ChatGPT hoort/leest, kijkt mee en bedient zelf. Geen Gemini API-key nodig. |
| ChatGPT | Gemini | ChatGPT hoort/leest en geeft elke actie als taak aan Gemini Computer Use. |
| Gemini | Claude | Gemini Live praat (snel) en geeft elke actie als taak aan Claude. |
| Claude | Claude | Claude leest je getypte opdrachten, kijkt mee en bedient zelf. Geen Gemini API-key nodig; geen spraak. |

ChatGPT loopt via de officiële **Codex-CLI** van OpenAI (`npm install -g @openai/codex`), ingelogd met je ChatGPT-account (knop *Inloggen met ChatGPT*). Gebruik telt mee voor je ChatGPT-abonnement; Vox ziet of bewaart de login niet. ChatGPT hoort je spraakopname zelf (model met audio, bijv. gpt-6.3-astra). Antwoorden worden voorgelezen met een Nederlandse Windows-stem als die geïnstalleerd is (Windows-instellingen → Tijd en taal → Spraak → Stemmen toevoegen); anders alleen als tekst. Een ChatGPT-beurt duurt een paar seconden, Gemini Live reageert binnen een seconde.

Hoe Vox ChatGPT zo snel mogelijk houdt:
- Het schermbeeld na een actie gaat als apart bericht naar de lopende beurt (ChatGPT ziet beelden in een tool-antwoord niet). Zo hoeft ChatGPT niet steeds opnieuw te kijken.
- De besturing denkt met effort *low* (de eerste actie komt ~1 s eerder dan met *medium*).
- Stappen die ChatGPT los na elkaar stuurt, horen bij één plan: mislukt er een, dan slaat Vox de rest van dat plan over in plaats van bijv. 30 s te wachten op een programma dat nooit gestart is.

Hoe Vox het verbruik van je ChatGPT-abonnement beperkt:
- Vox gebruikt een eigen Codex-map (`%LOCALAPPDATA%\Vox\codex`), los van je eigen Codex-instellingen, plugins, skills en MCP-servers. Daarom log je in Vox apart in met ChatGPT.
- Functies van Codex die Vox niet gebruikt, staan uit. Elke modelstap kost daardoor ~10.700 in plaats van ~17.000 invoertokens.
- Na 5 minuten stilte, of als het gesprek groot wordt, begint Vox een nieuw gesprek met een korte samenvatting. Oude schermbeelden gaan dan niet meer mee.
- Schermbeelden voor ChatGPT zijn maximaal 1280 px breed.
- Het log toont per stap hoeveel tokens er gebruikt zijn.

Claude kan op twee manieren (instellingen → *Claude gebruiken via*):

- **Je Claude-abonnement (standaard):** Vox start de officiële **Claude-CLI** (Claude Code, `claude.exe`) met jouw Claude-login. Gebruik telt mee voor je abonnement. Eenmalig inloggen in een terminal: `claude auth login`. Vox schermt de CLI af van je eigen Claude Code: geen eigen instellingen, hooks, plugins, skills of MCP-servers, geen ingebouwde tools (bestanden, shell); alleen de functies van Vox, via een eigen toolserver op 127.0.0.1 met een geheim token, plus zoeken op internet als dat aanstaat. Een `ANTHROPIC_API_KEY` wordt bewust niet doorgegeven. Let op: volgens Anthropic mogen apps van derden deze login niet aan anderen aanbieden; deze route is alleen voor eigen gebruik. Haal hem eruit als je Vox ooit verspreidt.
- **Wisselen van organisatie of abonnement:** kies in de instellingen bij *Claude-account* welke login Vox gebruikt. *Account toevoegen* opent een venster van de Claude-CLI en je browser; log in en kies daar de organisatie (bijv. je persoonlijke Pro of de Team-organisatie van je werk). Elk toegevoegd account heeft een eigen login in `%LOCALAPPDATA%\Vox\claude-accounts`. De standaardlogin is die van de Claude-CLI zelf; die verandert Vox niet. Het log toont bij elk Claude-gesprek welk account en abonnement gebruikt wordt.
- **Een API-sleutel:** Vox gebruikt de officiële **Anthropic-bibliotheek voor C#** en de Messages API met een sleutel van platform.claude.com. Je betaalt per token aan Anthropic. De sleutel staat versleuteld (DPAPI) in `%APPDATA%\Vox\claudekey.bin`; zonder sleutel gebruikt Vox `ANTHROPIC_API_KEY`. Je kiest het model in de instellingen: Opus 5.5 (slimst, $4 / $20 per miljoen tokens invoer / uitvoer), Sonnet 5.5 ($2 / $10) of Haiku 5.5 ($0,10 / $0,50). Claude verstaat geen spraak: met Claude als invoer typ je in de Vox-balk; wil je praten, kies dan Gemini of ChatGPT als invoer en Claude als besturing.

Hoe Vox Claude zuinig en snel houdt (de punten over cache en terugval gelden voor de API-sleutel; de CLI regelt de cache zelf):
- Vox houdt het gesprek zelf bij en zet er een cache-markering op: wat al eerder is verstuurd, kost bij de volgende stap een tiende.
- Claude denkt met effort *low*, en ziet het schermbeeld direct in het resultaat van elke actie.
- Na 5 minuten stilte (dan is de cache verlopen) of als het gesprek boven 40.000 tokens komt, begint Vox een nieuw gesprek met een korte samenvatting.
- Bij Opus en Sonnet staat de terugvaloptie van Anthropic aan: weigert het veiligheidsfilter een verzoek ten onrechte, dan neemt een ander Claude-model het binnen hetzelfde verzoek over.
- Het log toont per stap de tokens ("Claude-gesprek tokens stap" en "Claude-besturing tokens stap").

## Geheugen en tabbladen

- **Tabblad kiezen:** staat iets al open in een browser (Edge, Chrome, Brave, Firefox), dan kiest Vox dat tabblad (`select_tab`). Vox haalt het juiste browservenster naar voren en klikt op het tabblad, in plaats van de site opnieuw te openen.
- **Sessiegeheugen** (zolang Vox draait): welke vensters en tabbladen open staan, wat er geopend en gesloten is, en notities voor nu.
- **Globaal geheugen** (blijft bewaard in `%APPDATA%\Vox\memory.json`): wat Vox geleerd heeft, zoals waar een knop zit en wat hij doet, waar je iets bewaart, een werkwijze of een voorkeur. Het model legt dit zelf vast als het iets met moeite heeft uitgezocht, vooral in programma's en websites die het niet kent.
- **Zoeken op deze pc:** Start-menu, bureaublad, recent geopende bestanden, Windows Zoeken, en een korte scan van je gebruikelijke mappen en andere schijven.
- **Niet bij elke prompt:** het geheugen gaat niet standaard mee. Het model vraagt het op met `recall` als het iets nodig heeft. Opent of activeert Vox een programma of website waarover iets onthouden is, dan voegt Vox één korte regel toe aan het resultaat (hooguit eens per kwartier per onderwerp). Vox merkt ook zelf op als knoppen in een programma niet op naam te vinden zijn, en raadt dan aan direct te klikken.
- Vox onthoudt nooit wachtwoorden, codes of betaalgegevens. In de instellingen (tabblad *Geheugen*) zet je het geheugen uit, bekijk je wat er onthouden is en wis je alles.

## Goed om te weten

- **Echo-onderdrukking** (Windows Voice Capture DSP) staat standaard aan. Daardoor kun je Vox op speakers gebruiken zonder dat het zichzelf hoort. Hoort Vox zichzelf toch, zet dan *Microfoon dempen terwijl Vox spreekt* aan.
- Windows kan andere geluiden zachter zetten zodra Vox de microfoon opent. Dat komt doordat Windows het als een gesprek ziet. Je zet dit uit via Geluidsinstellingen → Meer geluidsinstellingen → tabblad *Communicatie* → *Niets doen*.
- **Bluetooth-koptelefoon:** zolang de microfoon open is, schakelt de koptelefoon over op gesprekskwaliteit. Bij push-to-talk kun je *microfoon tussendoor open houden* uitzetten. Het nadeel is dat het eerste woord dan soms wegvalt, omdat de headset zo'n 0,7 s nodig heeft om over te schakelen.
- De overlay staat niet op screenshots of schermopnames. Zo ziet de AI zijn eigen balk niet. Wil je de overlay toch opnemen, start Vox dan met `VOX_ALLOW_CAPTURE=1`.
- **Logs:** `%APPDATA%\Vox\logs`, met de gemeten latency per beurt. Zet *Uitgebreide protocol-log* aan om alle berichten van en naar Gemini te zien (zonder audio).

## Projectstructuur

```
src/Vox.App      WPF: overlay, instellingen, systeemvak, sneltoetsen
src/Vox.Core     VoxSession (orchestratie), instellingen, logging
src/Vox.Gemini   Live API WebSocket-client (BidiGenerateContent)
src/Vox.Audio    WASAPI-opname, echo-onderdrukking, afspelen
src/Vox.Automation  toetsenbordinvoer, vensters, apps starten
src/Vox.Vision   schermopname, wijzigingsdetectie, JPEG
tests/Vox.Tests  unit tests (dotnet test)
```
