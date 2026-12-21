# Vox voor Android: plan voor de proefversie

> **Doel van de proefversie:** laten zien dat Vox op een Android-telefoon werkt zoals op de pc. Je praat of typt, Gemini Live kijkt mee op het scherm en Vox tikt, veegt en typt in andere apps. Met zo veel mogelijk hergebruik van de bestaande C#-code, en zonder de pc-versie te breken.
>
> **Niet het doel:** een complete app voor Google Play. Na de proefversie beslissen we of en hoe we verder gaan (zie §8).

---

## 1. Uitgangspunten

- **Taal: C# met .NET for Android (`net10.0-android`)**, geen Kotlin. Alleen zo kan de bestaande code mee: het Gemini Live-protocol, de tools-structuur, het geheugen, de gesprekssamenvatting en de bevestigingslogica. De Android-API's (toegankelijkheid, audio, schermopname) zijn in .NET volledig beschikbaar.
- **Geen MAUI.** Een gewone Android-app met één Activity, een toegankelijkheidsservice en een voorgrondservice. MAUI voegt voor een overlay-app weinig toe en maakt de app groter en trager.
- **Alleen Gemini Live in de proefversie** (spraak en tekst, met je API-sleutel). ChatGPT en Claude via je abonnement draaien op de pc via de Codex-CLI en de Claude-CLI. Die bestaan niet op Android. Claude of OpenAI met een API-sleutel kan later.
- **Zelfde repo, eigen branch** (`feature/android`), app in `src/Vox.Android`. De pc-versie en alle bestaande tests blijven werken.
- **Alles zonder beheerdersrechten** (zie §6, fase 0).

---

## 2. Wat er nu van de code mee kan

Gemeten in de huidige code (0.1.1):

| Onderdeel | Regels | Windows-afhankelijk? | Op Android |
|---|---:|---|---|
| `Vox.Gemini`: Live-WebSocket, protocol, computer-use-client | ~640 | **Nee** (alleen `ClientWebSocket`/`HttpClient`) | **Direct mee.** Alleen het target framework wordt `net10.0`. |
| `ConversationDigest`, `ConfirmBroker`, `SpokenStop`, `ToolRegistry` | ~380 | Nee | Direct mee |
| Geheugen: `GlobalMemory`, `MemoryText`, `SessionMemory` | ~450 | Nauwelijks (paden) | Mee, met een Android-opslagmap |
| `ClaudeChat`, `ClaudeLiveConnection` (API-sleutel) | ~500 | Nauwelijks | Later mee (niet in de proefversie) |
| `ConfirmGate`: wanneer bevestigen | ~420 | Ja: leest vensters en knoppen via Windows | **De regels mee** (woordenlijsten zoals Verzenden, Opslaan, Kopen), de koppeling met het scherm nieuw |
| `VoxSession` | ~1400 | Ja: audio, schermopname, UI Automation | Proefversie: een **nieuwe, kleine `AndroidSession`**. Het ontvlechten van `VoxSession` komt pas daarna. |
| Tools: `ComputerTools`, `UiTools`, `DrawTools`, `MediaTools`, `PointerGuard` | ~1200 | Ja: muis, toetsenbord, vensters | **Nieuw voor Android**, met dezelfde toolnamen waar dat kan |
| `Vox.Audio`, `Vox.Vision`, `Vox.Automation`, `Vox.App` | — | Volledig Windows | Android-tegenhangers (zie §3) |
| `CodexAppServer`, `ClaudeCli*`, `SystemIndex` (Windows Zoeken) | — | Desktop-programma's | Niet op Android |

**Grofweg kan ongeveer een kwart van de code ongewijzigd mee.** Dat is precies het moeilijke en goed geteste deel: het protocol en de gesprekslogica.

---

## 3. Hoe Vox de telefoon bedient

| Vox op Windows | Android-tegenhanger | Opmerking |
|---|---|---|
| Schermbeeld (Graphics Capture) | `AccessibilityService.takeScreenshot` (Android 11+) | Geen toestemming per sessie nodig. Maximaal ongeveer 3 beelden per seconde. Reserve voor oudere telefoons: MediaProjection. |
| UI Automation (knoppen op naam) | Toegankelijkheidsboom (`AccessibilityNodeInfo`) | Bijna hetzelfde model: naam, rol, positie, klikbaar. `click_element` wordt `ACTION_CLICK` op de node. |
| Muisklik / slepen | `dispatchGesture` (tikken, lang drukken, vegen) | Coördinaten van het (verkleinde) schermbeeld terugrekenen, zoals nu |
| Typen | `ACTION_SET_TEXT` op het veld met focus | Betrouwbaarder dan toetsaanslagen nabootsen |
| Toetsen (Enter, Esc, Win) | `performGlobalAction`: Terug, Home, Recente apps, Meldingen; Enter via de IME-actie van het veld | |
| Programma openen | `PackageManager`: app zoeken op naam, starten met een launch-intent | Werkt ook voor "open youtube.com" via een URL-intent |
| Overlay-balk bovenin | Venster van het type `TYPE_ACCESSIBILITY_OVERLAY` | Geen extra toestemming "over apps tekenen" nodig |
| Microfoon (WASAPI + echo-onderdrukking) | `AudioRecord` met bron `VOICE_COMMUNICATION` en echo-onderdrukking, 16 kHz | In een voorgrondservice van het type *microphone* (verplicht sinds Android 14) |
| Spraak afspelen | `AudioTrack`, 24 kHz PCM | |
| Bevestigingspopup | Kaart in de overlay met Bevestigen/Annuleren, plus "ja"/"nee" | Dezelfde regels als op de pc |
| Noodstop | Knop in de overlay, plus "stop" zeggen | Muisbeweging valt weg; misschien later: zelf het scherm aanraken = stop |

---

## 4. Opbouw van de code

```
src/
  Vox.Gemini/        → target net10.0 (was net10.0-windows); verder ongewijzigd
  Vox.Shared/        → nieuw, net10.0: ConversationDigest, ConfirmBroker, SpokenStop,
                       ToolRegistry/ToolResult, geheugen, bevestigingsregels (woordenlijsten)
  Vox.Core/          → Windows, verwijst naar Vox.Shared (verder zoals nu)
  Vox.Android/       → nieuw, net10.0-android
      MainActivity          instellingen: API-sleutel (Android Keystore), toestemmingen, start/stop
      VoxAccessibilityService   scherm lezen, tikken/vegen/typen, schermbeeld, overlay
      VoxListenService      voorgrondservice: microfoon + afspelen
      AndroidSession        verbinding met Gemini Live, beurten, tools aanroepen (klein)
      Tools/                look_at_screen, list_ui, click_element, tap, swipe, type_text,
                            press (terug/home/enter), open_app, wait_for
```

- `Directory.Build.props` zet nu voor elk project `net10.0-windows…`. Projecten die gedeeld worden, krijgen hun eigen `TargetFramework`.
- De Windows-build bouwt `Vox.Android` niet mee, zodat `dotnet build` zonder Android-toolchain blijft werken. De Android-app krijgt een eigen solution-filter.

---

## 5. Wat de proefversie moet kunnen (testscenario's)

Op je eigen telefoon, met spraak en met getypte tekst:

1. "Open de rekenmachine en reken 12 keer 7 uit." Test `open_app`, `click_element` en het lezen van het resultaat.
2. "Zoek in Instellingen naar Bluetooth." Test typen in een zoekveld en de toegankelijkheidsboom.
3. "Open youtube.com in Chrome en scroll naar beneden." Test een URL-intent en vegen.
4. "Ga terug naar het startscherm." Test de globale acties.
5. Een **testscherm in de Vox-app zelf** met knoppen, een tekstveld en een "Verzenden"-knop. Daarmee test ik de bevestigingspopup en het tikken zonder je eigen apps te raken. Het is de Android-versie van de synthetische testvensters op de pc.

**Geslaagd als:**
- de scenario's 1 tot en met 5 meestal in één keer lukken;
- de eerste reactie op een opdracht binnen ongeveer 1,5 s komt;
- "Verzenden" altijd eerst om bevestiging vraagt;
- "stop" en de stopknop meteen werken.

---

## 6. Fasering

| Fase | Wat | Resultaat |
|---|---|---|
| **0. Toolchain** (geen adminrechten) | Een .NET 10 SDK in je gebruikersmap (via `dotnet-install.ps1`), met de Android-workload. Android SDK en Java via `dotnet build -t:InstallAndroidDependencies` in `%LOCALAPPDATA%`. Je telefoon koppelen via **draadloze foutopsporing** (`adb pair`), zodat er geen USB-driver nodig is. | `adb devices` ziet je telefoon; een lege app start erop |
| **1. Gedeelde code losmaken** | `Vox.Gemini` naar `net10.0`. `Vox.Shared` met de onderdelen uit §2. De pc-versie verwijst ernaar. | Pc-versie bouwt en alle tests slagen, ongewijzigd gedrag |
| **2. Telefoon bedienen** | Toegankelijkheidsservice: boom lezen, tikken, vegen, typen, schermbeeld, globale acties. Plus het testscherm. Eerst zonder AI, met een debugknop. | Vox tikt op "Verzenden" in het testscherm via de boom en via coördinaten |
| **3. Gemini Live koppelen** | `AndroidSession` op basis van `LiveClient`, de tools uit §4, en eerst tekstinvoer in de overlay. | Getypte opdracht → Gemini → actie op het scherm |
| **4. Spraak** | Voorgrondservice met microfoon en echo-onderdrukking, afspelen, "stop" en bevestigen met ja/nee | Scenario's 1–4 met spraak |
| **5. Veiligheid en afronding** | Bevestigingspopup met de regels van de pc, noodstop, schermen waar geen schermbeeld van mag. Latency meten. APK bouwen. | Scenario 5 slaagt; meetresultaten; APK om zelf te installeren |

Elke fase eindigt met iets dat je kunt bekijken. Na fase 2 weten we of de bediening goed genoeg werkt; dat is het grootste risico.

---

## 7. Beperkingen en risico's

- **Google Play:** apps die een toegankelijkheidsservice voor automatisering gebruiken, keurt Google streng. Voor de proefversie maakt dat niet uit (we installeren via adb of een APK), voor later wel.
- **"Beperkte instellingen" (Android 13+):** installeer je een APK via de browser of bestandsbeheer, dan moet je in de app-info eerst "Beperkte instellingen toestaan" kiezen. Pas daarna kun je de toegankelijkheidsservice aanzetten. Bij installeren via adb speelt dit meestal niet.
- **Beveiligde schermen:** bank-apps, wachtwoordvelden en sommige streaming-apps leveren een zwart schermbeeld (`FLAG_SECURE`). Vox ziet daar niets, en dat is ook goed.
- **Fabrikanten:** sommige merken (Xiaomi, Huawei, sommige Samsung-instellingen) beëindigen achtergrondservices agressief. Dan moet je Vox uitzonderen van batterijbesparing.
- **Accu en data:** continu luisteren en schermbeelden versturen kost stroom en mobiele data. Daarom alleen een schermbeeld bij een opdracht, zoals op de pc.
- **Wachtwoorden en betaalgegevens:** dezelfde regel als op de pc, Vox typt die nooit. Bij velden met `isPassword` weigert Vox.
- **App-grootte:** een .NET-Android-app is ongeveer 25 tot 40 MB. Dat is acceptabel.

---

## 8. Na de proefversie

Daarna beslissen we samen:

- **Doorgaan:** `VoxSession` ontvlechten, zodat pc en telefoon dezelfde sessielogica delen. Daarna komen het geheugen, ChatGPT of Claude met een API-sleutel, en een APK-release op GitHub naast de Windows-installer.
- **Of** het bij de proefversie laten als de bediening op Android te onbetrouwbaar blijkt.

---

## 9. Open vragen voor jou

1. **Welke telefoon en Android-versie** heb je? Android 11 of nieuwer maakt schermbeelden een stuk eenvoudiger.
2. **Mag ik de toolchain in je gebruikersmap installeren?**
   - Het gaat om een .NET SDK, de Android SDK en Java, samen ongeveer 4–6 GB.
   - Daarbij horen de licentievoorwaarden van de Android SDK, die je dan accepteert.
3. **Mag ik je telefoon koppelen via draadloze foutopsporing?** Jij zet die aan in de ontwikkelaarsopties en geeft me de koppelcode. Ik installeer dan alleen de Vox-proefapp en gebruik voor tests alleen het testscherm, de rekenmachine en Instellingen.
