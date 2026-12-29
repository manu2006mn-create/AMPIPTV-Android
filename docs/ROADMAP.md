# AMPIPTV — stare actuală și roadmap

Data auditului: 29 decembrie 2026. Versiunea din cod: 1.0.3 (.NET MAUI / C#).
Ținta principală: **Android (telefon/tabletă) + Android TV / Google TV**,
din același proiect MAUI. Model de funcții: player IPTV de tip SmartTV Club
(cod TV/QR, playlist adăugat de pe telefon, interfață de telecomandă),
cu branding propriu AMPIPTV.

## Ce face aplicația acum

- **Activare prin administrator**: utilizatorul introduce e-mailul, aplicația
  generează Device ID + cheie secretă (SecureStorage), se înregistrează la
  serverul existent (Cloudflare Worker, endpoint hardcodat în
  `Services/AmpDeviceService.cs`), așteaptă aprobarea adminului și
  abonamentul activ (polling la 8 secunde), apoi descarcă playlistul M3U
  de pe server și îl salvează în spațiul privat al aplicației.
- **TV în direct**: parsare M3U (`tvg-name`, `group-title`, `tvg-logo`,
  `tvg-id`), categorii din grupuri, căutare, favorite persistate,
  logo-uri descărcate și cache-uite (inclusiv SVG→PNG), player LibVLC,
  fullscreen automat pe Android TV, overlay de canale cu Sus/Jos + OK + Back.
- **Filme / Desene**: biblioteci **locale** (fișiere video de pe dispozitiv;
  pe Windows folder, pe Android import prin copiere în datele aplicației),
  cu căutare și redare LibVLC. Nu sunt VOD din playlist/Xtream.
- **Navigare**: D-pad tratat explicit doar pe ecranul de activare și în
  overlay-ul fullscreen; în rest se bazează pe focusul implicit MAUI.
  Manifestul declară leanback opțional și banner TV; orientare landscape.

## Probleme și riscuri găsite (fără valori secrete)

1. **Nu există adăugare manuală de playlist** (M3U URL/fișier sau Xtream) și
   nici cod TV/QR pentru telefon — playlistul vine doar de la admin.
   `Services/AccountStore.cs` (conturi M3U/Xtream, parolă în SecureStorage)
   și pachetul ZXing (cititor coduri) sunt prezente, dar nefolosite în UI.
2. **Fără EPG/XMLTV**, catch-up, control parental, playlisturi multiple,
   istoric/continuare vizionare, alegere pistă audio/subtitrare în UI.
3. **Stocare**: playlistul descărcat e text clar în AppData (URL-urile pot
   conține credențialele furnizorului), iar `android:allowBackup="true"`
   poate include datele aplicației în backup. De revizuit regulile de backup.
4. **Identitate aplicație**: `ApplicationId` e încă placeholder-ul de
   template (`com.companyname.…`) — trebuie schimbat înainte de distribuție,
   o singură dată și definitiv. README-ul repo-ului e minimal.
5. **Player**: LibVLC cu loguri de debug activate și în release; pachetul
   Android LibVLC e beta. Fără tratare vizibilă a buffering-ului/reconectării.
6. **Parser M3U**: numele se ia după ultima virgulă (se rupe la virgule în
   atribute/nume), doar HTTP/HTTPS (fără RTSP/UDP), ignoră `#EXTVLCOPT`
   (User-Agent/Referer cerute de unele streamuri), `tvg-chno` ignorat,
   sortarea alfabetică pierde ordinea/numerele din playlist, cheia de
   favorit pe `tvg-id` poate coliziona la id-uri duplicate. Există o
   suprascriere hardcodată a URL-ului pentru un canal numit, în
   `MainPage.xaml.cs` (de mutat în date/config, nu în cod).
7. **Biblioteci locale**: excluderi hardcodate după titluri de filme în
   scanare; importul pe Android copiază fișierele (dublează spațiul);
   placeholder-ul de căutare la Filme/Desene spune „canal".
8. **Cod**: `MainPage.xaml.cs` e un monolit de ~1.770 de linii; multe
   `async void` și `catch` generice; fără teste. Diacriticele românești sunt
   corupte (mojibake) în multe comentarii și unele texte din UI.
9. **Logo-uri**: descărcare de la URL-uri arbitrare din playlist, cu
   User-Agent de browser și Referer special pentru un CDN; limită 5 MB per
   fișier, dar cache fără expirare/limită totală; parsare SVG de la terți.
10. **Focus TV**: lipsesc stări vizuale de focus consistente și navigare
    D-pad explicită între header/categorii/canale/setări; de testat pe
    televizorul real (Android TV/Google TV al lui Petrut).

## Incrementul de asociere TV (integrat în cod, 29 decembrie 2026)

Integrat în aplicație, în panoul **Setări** (deci doar după activare,
fără a ocoli aprobarea administratorului):

- `Services/TvPairingClient.cs` — client de asociere prin cod de 6 cifre:
  `POST /api/pairings`, polling `GET /api/pairings/:code/playlist`
  (202 așteptare, 200 o singură dată, 404 expirat), timeout 10 minute,
  anulare, validarea URL-ului. Baza serverului e aceeași ca la activare
  (`AmpDeviceService.ServerBaseUrl`, un singur loc de configurare), iar
  cererile trimit identitatea dispozitivului (`X-Device-Id` /
  `X-Device-Secret`), ca serverul să lege codul de dispozitivul aprobat.
- UI în Setări: buton „GENEREAZĂ CODUL TV", cod mare, QR real generat
  local cu ZXing (spre pagina mobilă cu codul precompletat), stare
  (așteptare/succes/expirat/eroare), buton de anulare, navigabil D-pad.
- Playlistul primit se descarcă, se validează și se salvează prin
  mecanismul existent (`AmpDeviceService.SavePlaylistContentAsync`,
  același fișier `AMP-TV.m3u`), apoi canalele se reîncarcă prin
  `LoadPlaylistAsync`. URL-ul playlistului nu se loghează și nu se
  salvează în Preferences. O sincronizare ulterioară cu serverul poate
  suprascrie playlistul cu cel din portalul administratorului.

**Stare la 29 decembrie 2026, seara**: rutele `/api/pairings` și pagina
mobilă `/adauga` sunt implementate și testate local (mock KV, 14 verificări
trecute: creare cod, dispozitiv neaprobat/secret greșit respinse, stare
waiting/ready fără expunerea URL-ului, preluare o singură dată, cod fals
404, pagina mobilă), într-o copie de lucru a Worker-ului existent
(`manu-iptv`), cu backup local al scriptului și setărilor dinainte de
modificare. Stocarea asocierilor folosește KV-ul existent `USERS`, prefix
`pairing:`, TTL 10 minute (dacă se creează ulterior namespace-ul
`AMP_PAIRINGS` cu binding `PAIRINGS`, codul îl folosește automat).
**Deploy făcut la 29 decembrie 2026, seara**, după aprobarea lui Petrut,
cu bindings existente păstrate și secretele prin `keep_bindings`.
Verificări după deploy: pagina `/adauga` răspunde din exterior cu
formularul de adăugare, starea unui cod fals dă 404, ruta existentă `/`
răspunde ca înainte, iar scriptul deployat conține rutele noi. Rămâne
testul cap-coadă pe televizorul lui Petrut, cu dispozitivul lui aprobat.
Contractul implementat:

- `POST /api/pairings` (cu `X-Device-Id` + `X-Device-Secret`, dispozitiv
  activ) → `201 { code, expiresAt }`, cod 6 cifre, expirare 10 minute
- `POST /api/pairings/:code/playlist` cu `{ playlistUrl }` (de pe telefon)
- `GET /api/pairings/:code/playlist` (cu identitatea dispozitivului) →
  `202` așteptare, `200 { playlistUrl }` o singură dată apoi șters,
  `404` expirat/necunoscut
- `GET /api/pairings/:code` → stare, pentru pagina mobilă
- Pagina mobilă la `/adauga?cod=123456`: cod + link M3U, trimite la ruta
  de mai sus. Rate-limit pe IP/cod, fără logarea URL-ului playlistului.

## Pași următori, în ordinea recomandată

1. **Cloudflare**: făcut. Rutele `/api/pairings` + pagina `/adauga` sunt
   deployate în Worker-ul existent și verificate din exterior (pagina
   mobilă răspunde, cod fals 404, ruta `/` neschimbată).
2. **Test cap-coadă pe Android TV real**: generare cod, scanare QR,
   trimitere playlist de pe telefon, încărcare canale; navigare D-pad în
   Setări și focus vizibil pe butoanele noi.
3. **Playlist propriu**: import M3U (URL/fișier) și Xtream folosind
   `AccountStore`, playlisturi multiple, reîmprospătare automată.
4. **EPG XMLTV**: descărcare, potrivire pe `tvg-id`, program curent/următor
   în lista de canale și overlay.
5. **TV polish**: focus D-pad complet, numere de canal, istoric, subtitrări/
   audio, reconectare automată la căderea streamului, control parental.
6. **Build și distribuție Android**: `ApplicationId` definitiv, semnare,
   APK/AAB, test pe Android TV/Google TV real + telefon, apoi Google Play
   (inclusiv cerințele pentru Android TV) sau distribuție directă APK.
7. **Samsung Tizen / LG webOS (mai târziu, doar dacă se vrea acoperire mai
   largă)**: sunt platforme separate — aplicații web (HTML/JS) cu SDK-urile
   Tizen Studio / webOS, player și reguli de magazin proprii; APK-ul Android
   nu rulează pe ele. Backend-ul Cloudflare și contractul de asociere se pot
   refolosi neschimbate.

## Platforme, pe scurt

| Țintă | Cum se livrează | Stare |
|---|---|---|
| Android telefon/tabletă | Același proiect MAUI, UI tactil + responsive | Baza există |
| Android TV / Google TV | Același proiect, leanback + D-pad + banner | Ținta principală |
| Samsung Smart TV (Tizen) | Aplicație web separată, Samsung Apps | Mai târziu |
| LG Smart TV (webOS) | Aplicație web separată, LG Content Store | Mai târziu |
