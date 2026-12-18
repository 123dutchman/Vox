# Vox — spraakgestuurde computerbesturing met Gemini Live

> Doel: je praat of typt tegen je pc, Gemini Live luistert of leest mee en kijkt naar je scherm, en voert je opdracht direct uit met muis en toetsenbord. Zo min mogelijk vertraging tussen je opdracht en wat er gebeurt. Spraak en tekst lopen door elkaar in **één en dezelfde sessie**.

---

## 1. Keuze van programmeertaal

| Optie | Voordelen | Nadelen | Oordeel |
|---|---|---|---|
| **C# / .NET 10 (WPF)** | Directe toegang tot alle Windows-API's (Graphics Capture, SendInput, UI Automation, WASAPI) zonder tussenlaag. Eén proces, geen IPC. Snel, async/await, Native AOT mogelijk. .NET 10 SDK staat al op je machine. | Officiële Live-voorbeelden zijn er alleen voor Python/JS → we schrijven de Live-WebSocket-client zelf. Dat is een eenvoudig JSON-protocol. | ✅ **Gekozen** |
| Python | Officiële `google-genai` Live SDK | GIL, trager bij beeld coderen, lastig als nette Windows-app te verpakken, staat niet geïnstalleerd | ❌ |
| Electron / Node | Officiële JS SDK, makkelijke UI | Zwaar; muis, toetsenbord en schermopname via native modules; extra laag | ❌ |
| Rust | Maximale prestaties | Geen SDK, veel trager ontwikkelen; winst valt weg tegen netwerk- en modelvertraging | ❌ |

**Waarom dit voor latency weinig uitmaakt, en C# toch wint:** het grootste deel van de vertraging zit in netwerk en model (enkele honderden ms). Onze eigen pijplijn moet daar **< 50 ms** aan toevoegen. Dat lukt in C# makkelijk, en het grote voordeel is native toegang tot **UI Automation** en **Windows.Graphics.Capture**. Die zijn bepalend voor snelheid en precisie.

---

## 2. Architectuur

```
 ┌──────────── Vox.App (WPF, tray + overlay) ────────────┐
 │  status-pill · transcript · kill-switch hotkey        │
 └───────────────────────┬───────────────────────────────┘
                         │
              ┌──────────▼──────────┐
              │   Vox.Core          │  sessie-orchestrator, tool-registry,
              │   (Orchestrator)    │  veiligheid/bevestigingen, logging
              └─┬───────┬───────┬───┘
                │       │       │
   ┌────────────▼┐ ┌────▼─────┐ ┌▼──────────────┐ ┌──────────────────┐
   │ Vox.Audio   │ │Vox.Gemini│ │ Vox.Vision    │ │ Vox.Automation   │
   │ WASAPI in/  │ │Live WS-  │ │ Graphics      │ │ SendInput, UIA,  │
   │ uit + AEC   │ │client    │ │ Capture, JPEG │ │ vensters, apps   │
   └─────────────┘ └──────────┘ └───────────────┘ └──────────────────┘
```

### 2.1 Gemini Live-verbinding (`Vox.Gemini`)
- **Protocol:** `BidiGenerateContent` via `ClientWebSocket` (WSS), JSON met `System.Text.Json` source generators (geen reflectie, snel).
- **Model:** `gemini-live-1` (GA, aanbevolen voor productie) en als alternatief `gemini-4-live`. **Configureerbaar**, want de modelnamen veranderen snel. Bij de start van de bouw controleren we de actuele docs.
- **Instellingen voor minimale latency:**
  - `thinkingLevel: minimal` (de standaard, laagste latency)
  - Native audio-output (24 kHz PCM) → geen aparte TTS-stap
  - `inputAudioTranscription` en `outputAudioTranscription` aan voor het transcript in de UI
  - Server-VAD met `silence_duration_ms` ≈ 500 ms (standaard ~800 ms) → sneller einde-van-beurt
- **Lange sessies:** `contextWindowCompression: { slidingWindow: {} }` en `sessionResumption`. Zonder compressie stopt een sessie met audio + beeld na **2 minuten**. Bij `GoAway` (rond 57 min) verbinden we automatisch en naadloos opnieuw.
- **API:** Gemini API met een AI Studio-key (geen Vertex AI). De app verbindt direct met de key; ephemeral tokens zijn niet nodig omdat de key nooit in een browser terechtkomt.
- **API-key:** lokaal opgeslagen, versleuteld met DPAPI / Windows Credential Manager. Nooit in de code of in een config in platte tekst.

### 2.2 Audio (`Vox.Audio`)
- **Microfoon:** WASAPI-capture (NAudio), mono 16 kHz 16-bit PCM, in **blokken van 20–40 ms** die direct worden verstuurd (geen buffering).
- **Drie luistermodi**, wisselbaar in de overlay en met een hotkey, **zonder de sessie opnieuw te starten**:
  | Modus | Gedrag | Techniek |
  |---|---|---|
  | **Aan** (handsfree) | Luistert continu totdat je het uitzet. Starten en stoppen met één klik of hotkey (bijv. `Ctrl+Alt+Space`). | Audio wordt continu verstuurd; server-VAD bepaalt het einde van je zin. |
  | **Push-to-talk** | Luistert alleen zolang je de hotkey ingedrukt houdt. | Audio alleen tijdens het indrukken. Bij loslaten direct `audioStreamEnd` → het model reageert meteen, zonder de ~500 ms VAD-wachttijd. |
  | **Uit** | Microfoon helemaal dicht; alleen typen. | Geen audio-capture actief (ook het Windows-microfoonicoon verdwijnt). |
- **Echo-onderdrukking: altijd aan.** Je gebruikt koptelefoon en speakers even vaak, dus AEC moet in beide gevallen werken zonder dat je iets omzet. We gebruiken de Windows Voice Capture DSP (AEC + ruisonderdrukking), met de afspeelstream als referentie. Met een koptelefoon kost dat niets extra's.
  - **Vangnet voor speakers:** als de AEC toch niet goed genoeg blijkt (de AI onderbreekt zichzelf), is er een instelling "microfoon dempen terwijl Vox spreekt". Die is standaard uit, omdat je de AI dan niet meer kunt onderbreken met je stem.
  - We detecteren van welk type het afspeelapparaat is (headset of speakers) en tonen dat in de instellingen. Zo kan Vox per apparaat onthouden welke instelling werkt.
- **Speaker:** WASAPI low-latency playback van 24 kHz PCM met een kleine jitterbuffer (~60 ms).
- **Barge-in:** bij `server_content.interrupted` wordt de afspeelbuffer direct geleegd. Je kunt de AI dus altijd onderbreken, met je stem of door te typen.

### 2.3 Tekstinvoer en antwoordmodus
- **Zelfde Live-sessie:** getypte opdrachten gaan als tekst over dezelfde WebSocket (`realtimeInput.text` of `clientContent` met `turnComplete`, afhankelijk van wat het gekozen model ondersteunt). Het model heeft dus dezelfde context: je kunt iets zeggen en daarna typend verdergaan ("…en zet het in een tabel"), en andersom.
- **Sneller dan spraak:** een getypte opdracht hoeft niet te wachten op het einde-van-spraak (VAD, ~500 ms). Na Enter gaat hij direct naar het model.
- **Typen gebeurt in de overlay** bovenin het scherm (zie 2.8). Een globale hotkey (voorstel `Ctrl+Space`) zet de cursor direct in het invoerveld.
- **Focus teruggeven (belangrijk):** het invoerveld pakt de toetsenbordfocus. Vox onthoudt welk venster daarvoor actief was en zet dat **terug op de voorgrond voordat er acties worden uitgevoerd**. Anders typt de AI in zijn eigen invoerveld.
- **Antwoordmodus, los van hoe je de opdracht geeft** (dus ook bij spreken):
  | Modus | Gedrag |
  |---|---|
  | **Spraak + tekst** | Hardop antwoorden én de tekst tonen in de overlay. |
  | **Alleen tekst** | Geen geluid; het antwoord verschijnt alleen als tekst. Handig op kantoor of in een vergadering. |
  | **Alleen spraak** | Hardop, de overlay blijft compact. |
  - **Techniek:** native-audiomodellen antwoorden altijd met audio. Daarom blijft de sessie altijd audio ontvangen, en zet Vox `outputAudioTranscription` aan. In de modus "alleen tekst" wordt de audio niet afgespeeld en tonen we de transcriptie. Wisselen gaat daardoor **direct, zonder nieuwe sessie**. De tekst komt vrijwel gelijk met de audio binnen.
  - Wisselen met één klik in de overlay of met een hotkey.

### 2.4 Vision (`Vox.Vision`)
- **Opname:** `Windows.Graphics.Capture` (GPU, enkele ms per frame) via de WinRT-projectie in `net10.0-windows10.0.22621`.
- **Slim versturen in plaats van blind streamen:**
  - Maximaal 1 fps (limiet van de API). Alleen versturen als het scherm **echt veranderd** is (goedkope frame-diff op een verkleinde versie).
  - **Direct na elke actie** een vers frame, zodat het model het resultaat meteen ziet.
  - Verkleinen tot ~1280 px aan de lange kant, JPEG q≈70 via WIC, `mediaResolution` laag of middel → minder tokens, dus snellere verwerking.
- **Overlay onzichtbaar voor de AI:** `SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)` op het Vox-venster, zodat de AI zijn eigen UI niet ziet.
- **Multi-monitor:** standaard het scherm met het actieve venster, instelbaar.

**Zo is het gebouwd (fase 3, met metingen):**
- **Opname via GDI** (`StretchBlt` met HALFTONE in een herbruikbare DIB) in plaats van Graphics Capture. Gemeten op 3440x1440: ~60 ms opname + ~6 ms JPEG bij 1920 px. Graphics Capture of Desktop Duplication kan dit later naar ~20 ms brengen; de opname zit achter `ScreenCapturer`. De Vox-balk staat aantoonbaar niet in de opname (0 van 1824 pixels).
- **Beeldgrootte 1920 px, `mediaResolution` MEDIUM.** Leestest met UI-tekst op een ultrawide scherm: bij 1280 px haalt het model cijfers door elkaar (VK-35213 in plaats van VX-58213); bij 1920 px leest het alles goed. De latency is gelijk.
- **Drie modi:** *Uit*, *Bij opdrachten* (standaard) en *Doorlopend* (elke seconde, alleen bij verandering).
- **Bij opdrachten:**
  - Bij spraak gaat er een beeld mee zodra je begint te praten; bij push-to-talk zodra je de toets indrukt.
  - Bij typen gaat er een beeld mee zodra het invoerveld focus krijgt; Vox maakt dan ook al verbinding.
  - Bij Enter maakt Vox alleen een nieuw beeld als het vorige ouder is dan 1,5 s.
- **Een realtime-beeld moet ~300 ms vóór de tekst binnen zijn.** Bij 0 ms mist het model het vaak; bij 300 ms gaat het altijd goed. Vox wacht daarom maximaal 350 ms na een nieuw beeld, wat meestal niets kost.
- **Na elke actie zit het schermbeeld ín het tool-antwoord** (`functionResponses[].parts[].inlineData`). Een realtime-beeld dat midden in een beurt binnenkomt, gebruikt het model niet: getest met een vertraagd beeld en met `clientContent`. Is het scherm niet veranderd, dan gaat er alleen een korte melding mee.
- **Tool `look_at_screen`** om opnieuw te kijken (bijvoorbeeld na laden). De instructie zegt het beeld van het begin van de opdracht direct te gebruiken; anders vroeg het model nodeloos nog een keer om het scherm.
- **Lange sessie:** 16 min met elke 5 s een beeld (contextcompressie aan) bleef stabiel, en het model kende het laatste beeld.

### 2.5 Acties uitvoeren (`Vox.Automation`): de kern van snelheid en precisie

Live-spraakmodellen zijn **niet goed in exacte pixelcoördinaten**. Alleen vision gebruiken is daardoor traag (veel heen-en-weer) en onnauwkeurig. Daarom grijpen we in lagen in, van snel en betrouwbaar naar traag en flexibel:

| Laag | Methode | Voorbeeld | Snelheid |
|---|---|---|---|
| 1. Semantisch | Directe commando's, geen beeld nodig | `open_app("spotify")`, `hotkey("ctrl+t")`, `open_url(...)`, `focus_window("Outlook")` | ⚡⚡⚡ |
| 2. UI Automation | Accessibility-boom van het actieve venster → lijst met elementen en ID's | `click_element(17)`, `set_text(4, "hallo")`, `invoke`-pattern zonder muisbeweging | ⚡⚡ |
| 3. Set-of-Marks | Genummerde labels op het screenshot, gekoppeld aan de UIA-ID's | Model ziet "[17] Verzenden" in beeld → `click_element(17)` | ⚡⚡ |
| 4. Coördinaten | `click(x, y)` genormaliseerd 0–999 op het frame | Voor apps zonder accessibility (games, canvas) | ⚡ |
| 5. Computer Use-subagent | Aparte aanroep naar het Gemini Computer Use-model (Interactions API) voor lastige GUI-taken in meerdere stappen | "Zoek in deze webapp het rapport van vorige maand" | 🐢 maar precies |

**Computer Use-subagent (laag 5), uitgewerkt:**
- Het Live-model krijgt een tool `computer_use_task(goal)`. Die draait **op de achtergrond** (`NON_BLOCKING`), zodat je gewoon met Vox kunt blijven praten terwijl de taak loopt.
- De lus: screenshot → Computer Use-model (Interactions API, model instelbaar; actuele ID bij de bouw controleren) → acties (klik, typen, scrollen, sneltoets, slepen) → nieuw screenshot → herhalen tot het doel bereikt is of een maximum aantal stappen.
- Coördinaten komen genormaliseerd binnen (0–999) en worden omgerekend naar schermpixels, inclusief DPI-schaling en multi-monitor.
- Voortgang en de huidige stap zijn zichtbaar in de overlay. Met de noodstop of "stop" breek je de taak af. Risicovolle stappen vragen ook hier om bevestiging.
- Het Live-model kiest zelf wanneer het deze tool gebruikt. Vuistregel in de systeemprompt: eerst lagen 1–4, en Computer Use alleen als UIA geen bruikbare elementen geeft of na een mislukte poging.

**Zo is fase 6 gebouwd (met metingen):**
- **Geen apart Computer Use-model meer nodig:** de 2.5-preview is uitgefaseerd, en Gemini 3.x en 4 hebben de `computerUse`-tool ingebouwd. Vox gebruikt `generateContent` (stateless REST) met `environment: ENVIRONMENT_DESKTOP` en `enablePromptInjectionDetection: true`.
  - Standaardmodel is `gemini-3.8-flash`, instelbaar: `gemini-3.5-flash-lite` is het snelst, `gemini-4-hydrogen` het krachtigst.
- **Gemeten met een synthetisch testbeeld:** alle vier de geteste modellen klikken op ±1 promille nauwkeurig (schaal 0–1000). Per stap kost dat ~2 s (Flash-Lite) tot ~4–5 s (3.8 Flash, 4 Hydrogen).
- **Schermbeelden** moeten PNG zijn; JPEG in een `functionResponse` wordt geweigerd. Alleen de laatste 3 schermbeelden blijven in de geschiedenis.
- **De lus:** schermbeeld van de monitor met het actieve venster → actie(s) → 400 ms wachten → nieuw schermbeeld. Maximaal 40 stappen of 5 minuten. Alle 17 desktopacties zijn geïmplementeerd. "Meta" wordt Control (macOS-gewoonte), en wachtwoordvelden worden geweigerd.
- **In de Live-sessie:** `computer_use_task` is NON_BLOCKING (per functie; de rest blijft BLOCKING), en het resultaat komt binnen met `WHEN_IDLE`. Het model praat dus door en meldt het resultaat later. Zolang de taak loopt, worden andere invoertools geweigerd.
- **Bevestiging:** vraagt het model `require_confirmation`, dan pauzeert de taak. Vox stelt de vraag; jij antwoordt met je stem, door te typen, of met Toestaan/Weigeren in de overlay. Daarna stuurt `computer_use_continue` `safety_acknowledgement` mee.
- **Stoppen** gaat met `computer_use_stop` of met de noodstop. Klikt de subagent op een plek onder de Vox-balk, dan is de balk die klik lang doorlaatbaar.
- **Test met echte key** op een webapp die volledig in een `<canvas>` is getekend (UIA ziet alleen het document):
  - "open het rapport van november en vertel de omzet": 2 stappen, ~16–20 s, omzet correct gelezen;
  - "verstuur het naar het team": de taak pauzeerde, Vox vroeg om bevestiging, en na "ja" werd het rapport verstuurd.
  - Het Live-model zelf las dezelfde omzet met `click_at` en schermbeelden twee keer verkeerd (49.210 / 49.215 in plaats van 48.210).

**Zo is fase 4 gebouwd (met metingen):**
- **UI Automation via UIA3 COM** (`Interop.UIAutomationClient`, zonder extra afhankelijkheden).
  - Eén cross-process-aanroep per snapshot dankzij een cache request.
  - Gemeten: ~40 ms voor een WPF-venster, 100–170 ms voor een webpagina in Edge, ~590 ms voor Verkenner (eerste keer).
  - De client wordt op een MTA-thread aangemaakt, nooit op de UI-thread.
- **Open pop-ups** van hetzelfde programma (menu's, keuzelijsten, meldingen) komen mee in de snapshot. Heeft een pop-up de focus, dan geldt het hoofdvenster erachter als doel.
- **Klikken** gaat eerst via Invoke, Toggle, Select of ExpandCollapse (de muis beweegt niet); lukt dat niet, dan via een echte muisklik. Invoke kan blokkeren als er een modaal dialoogvenster opengaat; daarom wacht Vox maximaal 1,5 s.
- **`set_text`** focust het veld, doet Ctrl+A en typt. Dat werkt beter voor webformulieren dan ValuePattern.SetValue. Daarna wacht Vox tot het veld de tekst echt bevat.
- **Set-of-Marks:** `get_ui_elements` stuurt een schermbeeld mee met roze genummerde labels.
- **Snelheid:** `click_element(name=...)` zoekt en klikt in één rondgang.
- **Test met echte key:** "vul Aan en Onderwerp in, vink Herinnering aan en klik op Verzenden" lukte in een WPF-venster in 5 tool-aanroepen (~4,4 s tot de laatste klik). Op een webpagina in Edge lukte hetzelfde, inclusief het wegklikken van een vertaal-pop-up met `click_at`. Het meeste van die tijd zit in de rondgangen naar het model; dat pakt fase 5 aan.
- **Vergrendeld scherm:** Windows weigert dan alle invoer, en Vox meldt dat nu duidelijk.
- **Tekenen en slepen** (`draw_shape`, `draw_path`, `drag`), toegevoegd op verzoek voor Paint.
  - De muisbeweging wordt elke 4 px geïnterpoleerd en gedoseerd (~1,5 ms per stap). Anders voegt Windows bewegingen samen en tekent de app rechte stukken.
  - Na tekenen wordt altijd een schermbeeld gestuurd: een dunne potloodlijn valt onder de drempel van de wijzigingsdetectie.
  - Test met echte key in een eigen Paint-venster: cirkel, vierkant en ster in ~6 s, plus een rood huisje uit losse vormen. Kleuren kiezen gaat het best met `click_element(name="Rood")`.

**Invoer:** `SendInput` voor muis en toetsenbord. Typen gaat via `KEYEVENTF_UNICODE`: werkt met elke layout en is snel. Lange teksten plakken we via het klembord.

### 2.6 Tools ontwerpen voor lage latency
Elke tool-ronde kost een volledige model-beurt (ordegrootte 300–800 ms). De belangrijkste winst zit dus in **minder rondes**:
1. **Macro-tool `perform_actions([...])`:** het model stuurt meerdere stappen in één aanroep (bijv. `open_app` → `wait_for_window` → `type` → `enter`).
2. **Rijke tool-responses:** elk resultaat bevat direct een compacte UIA-snapshot van de nieuwe staat en het venstertitel. Het model hoeft dan niet apart te vragen wat er nu op het scherm staat.
3. **Slim wachten:** `wait_for_window` en `wait_for_element` met UIA-events in plaats van vaste `sleep`s.
4. **Gedrag van function calls:** acties als `BLOCKING` (zodat de volgorde klopt). Responses met scheduling `SILENT` of `WHEN_IDLE`, zodat het model niet bij elke stap gaat praten. Bij een onderbreking annuleren we lopende acties (de server stuurt de geannuleerde ID's mee).
5. **Korte systeemprompt** (Nederlands): "Voer uit, praat kort, bevestig alleen bij risicovolle acties."

**Zo is fase 5 gebouwd (met metingen):**
- **Bursts in plaats van een macro-tool.** Gemini stuurt uit zichzelf meerdere function calls tegelijk; ze komen als losse berichten binnen op hetzelfde moment. Een aparte `perform_actions`-tool zou dat dubbelen, dus Vox behandelt zo'n burst als één plan:
  - de stappen lopen in volgorde;
  - alleen na de laatste stap gaat er een schermbeeld mee (scheelt ~300 ms per stap);
  - mislukt een stap, dan worden de rest van de burst overgeslagen, met de reden erbij.
- **Impliciet wachten:** `click_element` en `set_text` op naam zoeken tot 3 s naar het element, ook in een dialoogvenster of pagina die net opengaat. Staat het venster 1,2 s stil, dan stopt Vox eerder. Bij "niet gevonden" noemt Vox welke namen er wel zijn.
- **Rijke antwoorden:** wordt een ander venster actief, dan stuurt Vox de elementenlijst (max. 40) direct mee in `ui_elements`. Dat scheelt een rondgang met `get_ui_elements`.
- **Na een klik zonder zichtbaar effect** kijkt Vox nog tot 0,6 s of er iets verschijnt, zodat het model niet dubbel klikt.
- **`wait_for`** wacht op een venstertitel, element of tekst op het scherm.
- **Chromium-apps** (Edge, Chrome, Teams, VS Code) bouwen hun toegankelijkheidsboom pas als iemand erom vraagt. Vox warmt die op bij het begin van een beurt, en vraagt opnieuw tot de pagina-inhoud er is (eenmalig per venster).
- **Instructies:** stuur alle stappen in één keer, klik op naam zoals je die leest, begin niet met `get_ui_elements`.
- **Gemeten** (gemiddelde tijd tot de laatste actie, drie vaste taken achter een synthetische achtergrond):

  | Taak | Voor | Na | Modelrondes voor → na |
  |---|---|---|---|
  | Formulier: 2 velden, vinkje, Verzenden | 4,2 s | 2,3 s | 2 → 1 |
  | Dialoog: knop, dialoogveld, OK, Verzenden | 7,3 s | 4,1 s (incl. 0,7 s bewuste vertraging van de testapp) | 7–8 → 1 |
  | Webformulier in Edge | 6,5 s (2× mislukt) | 2,0 s (3× goed) | 2–7 → 1 |

- **Na de taak:** de tekst van het antwoord verschijnt ~0,7 s na de laatste actie. De beurt is pas klaar als het gesproken antwoord helemaal gegenereerd is, ook in de modus "alleen tekst", want het native-audiomodel antwoordt altijd met audio.

### 2.7 Veiligheid
- **Noodstop:** globale hotkey (bijv. `Ctrl+Alt+Esc`) die direct alle acties stopt en de microfoon dempt. Ook met de stem: "stop".
- **Bevestiging** voor risicovolle acties (verwijderen, mails versturen, aankopen, systeeminstellingen): met je stem, door te typen, of met een knop in de overlay.
- **Nooit wachtwoorden of betaalgegevens typen.** Wachtwoordvelden (UIA `IsPassword`) worden geblokkeerd.
- **Prompt injection:** tekst op het scherm (webpagina's, mails) kan instructies bevatten. De systeemprompt zegt dat alleen de gebruiker opdrachten geeft (via de microfoon of het invoerveld van Vox), en risicovolle acties hebben altijd bevestiging nodig.
- **Actielog** van alles wat Vox heeft gedaan, zichtbaar in de UI.
- **UIPI-beperking:** een gewone app kan geen invoer sturen naar vensters die als administrator draaien. Optioneel kan Vox zelf "als administrator" starten.

### 2.8 Gebruikersinterface (`Vox.App`)

**Overlay bovenin het scherm** (het hoofdscherm van Vox):

```
 ┌────────────────────────────────────────────────────────────┐
 │ 🎙 Aan ▾ │ Typ een opdracht…                  │ 💬 ▾ │ ● │ ✕ │
 ├────────────────────────────────────────────────────────────┤
 │ Vox: Ik heb Kladblok geopend en "hallo wereld" getypt.     │
 │ ▸ open_app(notepad) ✓   ▸ type_text ✓                      │
 └────────────────────────────────────────────────────────────┘
```
- **Links:** luisterknop. Klik = luisteren aan/uit; het pijltje kiest de modus (aan / push-to-talk / uit). De knop kleurt mee met het geluidsniveau van je stem, zodat je ziet dat hij je hoort.
- **Midden:** invoerveld. Enter verstuurt, Esc annuleert, pijltje omhoog haalt eerdere opdrachten terug.
- **Rechts:** antwoordmodus (spraak + tekst / alleen tekst / alleen spraak), een statuslampje (luistert · denkt · voert uit · spreekt) en de noodstop.
- **Antwoordvak:** klapt open onder de balk met het laatste antwoord en de uitgevoerde acties. Het sluit vanzelf na een paar seconden. Klik erop voor de volledige geschiedenis: gesproken en getypte opdrachten door elkaar, plus het actielog.
- **Ruimte sparen:** als je Vox niet gebruikt, krimpt de balk tot een smal pilletje bovenaan het scherm. Bij hover, de hotkey of wanneer Vox iets zegt, klapt hij uit. Zo bedekt hij geen tabbladen of titelbalken. Positie (midden of een hoek) en monitor zijn instelbaar, en hij is te verslepen.

**Technische details van de overlay:**
- WPF-venster zonder rand, `Topmost`, transparante achtergrond met afgeronde hoeken, `WS_EX_TOOLWINDOW` (niet in Alt+Tab of de taakbalk).
- **Klikken zonder focus te stelen:** de knoppen gebruiken `WS_EX_NOACTIVATE`. Luisteren aan/uit zetten haalt dan de focus niet weg uit het venster waarin je werkt. Alleen het invoerveld neemt focus, en die geeft Vox terug zodra je een opdracht verstuurt (zie 2.3).
- **Onzichtbaar voor de AI:** `SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE)`, zodat de overlay niet in de screenshots staat en de AI er niet op klikt.
- DPI-bewust per monitor (Per-Monitor V2), zodat hij scherp blijft op elk scherm.

**Verder:**
- Pictogram in het systeemvak voor instellingen, afsluiten en het tonen of verbergen van de overlay.
- Instellingen: API-key, modellen (Live en Computer Use), microfoon en speaker, hotkeys, luistermodus, antwoordmodus, positie van de overlay, monitor, "microfoon dempen terwijl Vox spreekt".
- Uitlevering als **single-file executable** (`dotnet publish`, eventueel Native AOT).

---

## 3. Latency-budget (doel)

| Stap | Doel |
|---|---|
| Mic → WebSocket (chunk 20–40 ms) | ≤ 40 ms |
| Einde spraak gedetecteerd (VAD) | ~500 ms stilte |
| Getypte opdracht → WebSocket (na Enter) | ≤ 5 ms, geen VAD-wachttijd |
| Model → eerste tool-call / audio | 300–800 ms (model/netwerk) |
| Tool-uitvoering (SendInput/UIA) | 5–50 ms |
| Nieuw frame na actie | ≤ 30 ms opname + encode |

We loggen tijdstempels in elke fase (spraak-einde, eerste server-bericht, tool-call, actie klaar), zodat we gericht kunnen optimaliseren.

---

## 4. Projectstructuur

```
Vox/
├─ Vox.sln
├─ src/
│  ├─ Vox.App/          WPF: tray, overlay, instellingen
│  ├─ Vox.Core/         orchestrator, tool-registry, veiligheid, logging
│  ├─ Vox.Gemini/       Live WebSocket-client + protocol-DTO's
│  ├─ Vox.Audio/        WASAPI capture/playback, AEC
│  ├─ Vox.Vision/       Graphics Capture, diff, JPEG, Set-of-Marks
│  └─ Vox.Automation/   SendInput, UI Automation, vensters, app-launcher
└─ tests/
   └─ Vox.Tests/
```

**Packages:** NAudio (WASAPI) · FlaUI.UIA3 (UI Automation) · Microsoft.Windows.CsWin32 (P/Invoke: SendInput, DisplayAffinity, hotkeys) · H.NotifyIcon.Wpf (tray) · System.Text.Json (source gen).

---

## 5. Fasering

| Fase | Inhoud | Klaar wanneer |
|---|---|---|
| **0. Skelet** ✅ | Solution, projecten, config, veilige opslag van de API-key, logging | App start in het systeemvak |
| **1. Spraak- en tekstlus + overlay** ✅ (tekstlus getest met echte key; spraak via synthetische stem getest) | Mic → Live → speaker, barge-in, AEC, drie luistermodi, tekstinvoer in dezelfde sessie, drie antwoordmodi, overlay bovenin (invoerveld, antwoorden, luisterknop), latency-logging | Vloeiend Nederlands gesprek, reactie < ~1 s; door elkaar praten en typen werkt met gedeelde context; werkt met koptelefoon én speakers |
| **2. Basistools** ✅ (getest met echte key) | `open_app`, `hotkey`, `press_key`, `type_text`, `open_url`, `focus_window`, noodstop, focus teruggeven na typen in de overlay | "Open Kladblok en typ hallo wereld" werkt, gesproken én getypt |
| **3. Vision** ✅ (getest met echte key) | Graphics Capture, frame-diff, frame na actie, overlay uitgesloten van opname, compressie + resumption | AI beschrijft correct wat er op het scherm staat; sessie > 15 min stabiel |
| **4. UIA-grounding** ✅ (getest met echte key: WPF-formulier, webpagina in Edge, Verkenner) | `get_ui_elements`, `click_element`, `set_text`, Set-of-Marks, fallback `click(x,y)` | "Klik op Verzenden" werkt in Outlook, Verkenner en de browser |
| **5. Snelheid** ✅ (gemeten met echte key: taken in meerdere stappen 2–3× sneller) | `perform_actions`-macro, rijke responses, `wait_for_*`, promptafstemming | Taken in meerdere stappen merkbaar sneller (gemeten) |
| **6. Computer Use** ✅ (getest met echte key op een canvas-webapp zonder UIA, inclusief bevestiging) | Subagent-tool `computer_use_task` op de achtergrond, voortgang in de overlay, afbreken met de noodstop | Lastige webapp-taak lukt zonder UIA |
| **7. Afwerking** | Bevestigingen, geschiedenis en actielog, instellingenscherm, single-file publish | Installeerbare `.exe` |

---

## 6. Beslissingen
| Onderwerp | Besluit |
|---|---|
| Luisteren | Drie modi: aan/uit (starten en stoppen), push-to-talk, volledig uit |
| Antwoorden | Instelbaar, los van spreken of typen: spraak + tekst, alleen tekst, alleen spraak |
| API | Gemini API met AI Studio-key |
| Computer Use | Meenemen (fase 6) |
| Audio | Koptelefoon en speakers even vaak → echo-onderdrukking altijd aan, plus een vangnet-instelling |
| UI | Compacte overlay bovenin het scherm met invoerveld, antwoorden en luisterknop |

**Nog te bevestigen (standaardwaarden, later aan te passen in de instellingen):** hotkeys `Ctrl+Space` (invoerveld), `Ctrl+Alt+Space` (luisteren aan/uit of push-to-talk) en `Ctrl+Alt+Esc` (noodstop).

## Bronnen
- Gemini Live API: https://aistudio.google.com/docs/live-api (capabilities, tools, session-management)
- Modellen: https://aistudio.google.com/docs/models
- Computer Use: https://aistudio.google.com/docs/computer-use
