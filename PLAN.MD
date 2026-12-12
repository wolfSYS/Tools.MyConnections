# PLAN.MD — Connection-Liste inkrementell laden (Startup-Freeze beheben)

> **Status:** Investigation abgeschlossen, **noch kein Code geändert**.
> Dieses Dokument beschreibt Ursache, Ziel-Architektur und die konkreten Umsetzungsschritte.

---

## 1. Problem (Beobachtung des Nutzers)

- Das Fenster erscheint **sofort**, aber die Liste bleibt **> 1 Minute leer** (Lade-Indikator dreht).
- Die UI ist währenddessen **bedienbar** (kein Hard-Freeze) — es fehlt nur die Liste.
- Die Liste wird erst angezeigt, wenn **alle** Items geladen sind.
- **Soll:** Die Liste soll sofort erscheinen; Items/Infos sollen erscheinen, sobald sie verfügbar sind. Hostnames dürfen nachladen.

---

## 2. Ursachenanalyse (gemessen & im Code verifiziert)

### 2.1 Hauptursache: DNS-Blockade im ersten Collection-Durchlauf

`BackgroundConnectionService.StartAsync` (Poll-Loop, 15 s) macht im **ersten** Durchlauf:

```
connections = await Task.Run(() => ConnectionCollector.GetAllOutgoingConnections());
OnConnectionsUpdated?.Invoke(this, connections);   // <-- Liste erscheint ERST HIER
```

`GetAllOutgoingConnections()` ruft am Ende **`ResolveHostNames(result)`** auf — also
Reverse-DNS für **jede** Verbindung, **bevor** die Methode zurückkehrt und die UI
überhaupt etwas anzeigen kann.

**Gemessene Fakten auf dieser Maschine:**
- Ein Reverse-DNS-Lookup dauert **~4,5 s**; 3 von 5 getesteten IPs schlagen **komplett fehl** (Timeout).
- `Process.MainModule` ist schnell (2–8 ms) — **nicht** der Engpass.
- Internet/Update-Server sind schnell (update.xml 247 ms, GitHub-API 74 ms) — **nur DNS ist langsam**.

`ResolveHostNames` begrenzt zwar jeden Lookup auf **2 s** (`HostNameLookupTimeout`) mit
`MaxDegreeOfParallelism = 8`, aber:

```
Gesamtzeit ≈ (Anzahl Verbindungen / 8) × 2 s
```

Der Collector erfasst **alle** TCP-Zeilen mit Remote-Adresse — **inkl. TIME_WAIT / CLOSE_WAIT**.
Diese können sich stark anhäufen (Browser, viele kurzer Verbindungen). Bei vielen
Verbindungen addiert sich die DNS-Zeit daher schnell auf **Minuten**. Die Liste wartet
geduldig, bis der **ganze** Batch (inkl. DNS) fertig ist.

### 2.2 Verstärkende Faktoren im Code

| # | Datei | Problem |
|---|-------|---------|
| a | `Models/NetworkConnectionInfo.cs` | Implementiert **nicht** `INotifyPropertyChanged`. Ein später gesetzter `RemoteHostName` aktualisiert die UI **nicht**. |
| b | `Models/NetworkConnectionInfo.cs` | `RemoteHostName`-Getter **fällt auf blockierendes `GetHostName()` zurück** (DNS). Ist `_remoteHostName` unset und die IP nicht im Cache, **blockiert der UI-Thread**. |
| c | `Models/NetworkConnectionInfo.cs` | `RemoteConnection`-Getter hat einen **Präzedenz-Fehler**: `RemoteHostName + " : " + RemotePort ?? RemoteAddress?.ToString() + RemotePort` — die `??`-Verzweigung ist **toter Code** (String-Konkatenation ist nie null). |
| d | `ViewModels/Pages/ConnectionsViewModel.cs` | `UpdateConnections` macht **`Clear()` + neu `Add()`** — keine inkrementelle Aktualisierung möglich. |
| e | `ViewModels/Pages/PagesBaseViewModel.cs` | `_showProgress = true` ist **Default** und wird beim Start **nie** ausgeblendet → Lade-Indikator dreht weiter. |
| f | `Helpers/ConnectionCollector.cs` | `ResolveHostNames` erzeugt bei Timeout **dangling Tasks** (`Task.Delay`-Race), die Thread-Pool-Threads blocken. |

---

## 3. Ziel-Architektur

**Prinzip: Die Liste wird vom DNS entkoppelt.**

```
HEUTE (blockiert):
  Loop:  [Collect + DNS (langsam)]  ->  OnConnectionsUpdated  ->  Liste erscheint

ZIEL (sofort):
  Loop:  [Collect (schnell, ohne DNS)]  ->  OnConnectionsUpdated  ->  Liste erscheint SOFORT
                                          ->  [DNS im Hintergrund]  ->  OnHostNameResolved (pro Item)
                                                                      ->  Hostname füllt sich nach
```

- **Phase 1 (Pflicht):** DNS aus dem Collection-Pfad entfernen → Liste erscheint in Millisekunden.
- **Phase 2 (Pflicht):** Hostnames im Hintergrund auflösen und **itemweise** nachliefern
  (`INotifyPropertyChanged` → UI aktualisiert sich automatisch).
- **Phase 3 (Pflicht):** Collection **Item für Item streamen**, damit die Liste sichtbar
  wächst (statt alles auf einmal); Lade-Indikator-Logik reparieren.

---

## 4. Umsetzungsschritte

### Schritt 1 — `NetworkConnectionInfo` change-notifying machen  *(Fundament)*

**Datei:** `ConnectionMgr/Models/NetworkConnectionInfo.cs`

1. `INotifyPropertyChanged` implementieren (Property `PropertyChanged` + Helper
   `OnPropertyChanged([CallerMemberName])`).
2. `RemoteHostName`:
   - **Getter:** nur `_remoteHostName` zurückgeben, **ohne** DNS-Fallback.
     Fallback auf die IP-Adresse (nicht blockierend):
     `get => _remoteHostName ?? RemoteAddress?.ToString() ?? string.Empty;`
   - **Setter:** `_remoteHostName = value;` und dann
     `OnPropertyChanged(nameof(RemoteHostName)); OnPropertyChanged(nameof(RemoteConnection));`
     (beide, weil `RemoteConnection` aus `RemoteHostName` abgeleitet ist).
3. `RemoteConnection`-Getter **korrigieren** (Präzedenz-Bug):
   ```csharp
   get => string.IsNullOrEmpty(RemoteHostName)
       ? (RemoteAddress?.ToString() ?? "") + RemotePort
       : RemoteHostName + " : " + RemotePort;
   ```
4. **Nicht** `NormalizedProcessPath`/`LocalConnection`/`StateProtInfo` ändern —
   diese sind stabil und brauchen kein Change-Notification.

> **Warum:** Ohne `INotifyPropertyChanged` kann ein nachträglich gesetzter Hostname
> die UI nicht aktualisieren. Das ist die Voraussetzung für "Hostname füllt sich nach".

---

### Schritt 2 — DNS aus `GetAllOutgoingConnections` entfernen  *(Kernfix)*

**Datei:** `ConnectionMgr/Helpers/ConnectionCollector.cs`

1. In `GetAllOutgoingConnections()` den Aufruf `ResolveHostNames(result);` **entfernen**.
   Die Methode gibt die Connections **sofort** (IP, Port, ProcessPath) zurück.
2. `ResolveHostNames` **umbauen** zu einer wiederverwendbaren, asynchronen Methode,
   die **pro aufgelöster Verbindung** einen Callback auslöst und saubere
   Cancellation/Timeout verwendet (keine dangling Tasks):

   ```csharp
   public static async Task ResolveHostNamesAsync(
       IReadOnlyList<NetworkConnectionInfo> connections,
       Action<NetworkConnectionInfo, string> onResolved,
       CancellationToken ct = default)
   {
       var targets = connections
           .Where(c => c.RemoteAddress is { } ra && ra.IsPublic())
           .ToList();

       await Parallel.ForEachAsync(
           targets,
           new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
           async (conn, token) =>
           {
               try
               {
                   // GetHostName() nutzt den 5-Minuten-Cache; bei Cache-Hit sofort,
                   // sonst blockierender DNS-Lookup (läuft hier auf Background-Threads).
                   var name = await Task.Run(
                       () => conn.RemoteAddress.GetHostName(),
                       token);
                   if (!string.IsNullOrEmpty(name))
                       onResolved(conn, name);
               }
               catch (OperationCanceledException) { }
               catch { /* Hostname bleibt leer – UI zeigt IP */ }
           });
   }
   ```

   > Hinweis: `GetHostName()` ist synchron/blockierend. Der Aufruf läuft in
   > `Task.Run` auf Thread-Pool-Threads. Für einen harten Timeout pro Lookup kann
   > zusätzlich `Task.WhenAny(lookup, Task.Delay(2s, token))` verwendet werden —
   > **wichtig:** beim Timeout den Lookup **nicht** als "fertig" behandeln, sondern
   > einfach laufen lassen (Cache füllt sich nach).

3. `GetProcessPath` **unverändert** lassen (gemessen schnell).

---

### Schritt 3 — `BackgroundConnectionService`: DNS im Hintergrund starten

**Datei:** `ConnectionMgr/Services/BackgroundConnectionService.cs`

1. **Neues Event** ergänzen:
   ```csharp
   public event EventHandler<(NetworkConnectionInfo Connection, string HostName)> OnHostNameResolved;
   ```
2. Im Poll-Loop **nach** `OnConnectionsUpdated`:
   - Vorangehenden Resolver abbrechen (falls noch aktiv), damit sich keine Tasks
     stapeln: `_resolveCts?.Cancel(); _resolveCts = new CancellationTokenSource();`
   - DNS **fire-and-forget** starten (nicht awaiten, damit der 15-s-Loop nicht blockiert):
     ```csharp
     _ = ConnectionCollector.ResolveHostNamesAsync(
             connections,
             (conn, name) => OnHostNameResolved?.Invoke(this, (conn, name)),
             _resolveCts.Token);
     ```
3. `StopAsync`: `_resolveCts?.Cancel()` ergänzen.

> **Warum fire-and-forget:** Der Loop soll alle 15 s weiterlaufen. Die DNS-Auflösung
> darf den Loop nicht blockieren. Der 5-Minuten-Cache in `IpAddressExtensions`
> verhindert, dass bei jedem Durchlauf erneut auf DNS zugegriffen wird.

---

### Schritt 4 — `ConnectionsViewModel`: Hostnames itemweise annehmen

**Datei:** `ConnectionMgr/ViewModels/Pages/ConnectionsViewModel.cs`

1. In `OnNavigatedToAsync` **zusätzlich abonnieren**:
   `_backgroundService.OnHostNameResolved += BackgroundService_OnHostNameResolved;`
   In `OnNavigatedFromAsync` **dasselbe unsubscriben**.
2. Handler (läuft auf Background-Thread → auf UI-Thread dispatchen):
   ```csharp
   private void BackgroundService_OnHostNameResolved(
       object sender, (NetworkConnectionInfo Connection, string HostName) e)
   {
       Application.Current.Dispatcher.BeginInvoke(() =>
       {
           // Nur aktualisieren, wenn das Item noch in der Liste ist
           // (eine neue Collection könnte es bereits ersetzt haben).
           if (_connections.Contains(e.Connection))
               e.Connection.RemoteHostName = e.HostName;   // Setter -> PropertyChanged -> UI
       });
   }
   ```
3. **Lade-Indikator beim Start ausblenden:** In `LoadInitialData()` (bzw. nach dem
   ersten `UpdateConnections`) `SetProgressAsync(false)` aufrufen, damit der
   Progress-Ring nicht endlos dreht.

> **Warum `Contains`-Check:** Nach einer neuen Collection (alle 15 s) sind alte
> `NetworkConnectionInfo`-Objekte aus der Liste entfernt. Ein späte
> `OnHostNameResolved`-Meldung für ein altes Objekt darf die UI nicht mehr stören.

---

### Schritt 5 *(Pflicht)* — Collection streamen: Liste wächst Item für Item

**Dateien:** `ConnectionMgr/Helpers/ConnectionCollector.cs`,
`ConnectionMgr/Services/BackgroundConnectionService.cs`,
`ConnectionMgr/ViewModels/Pages/ConnectionsViewModel.cs`

Die Collection wird **nicht mehr als ganzer Batch** zurückgegeben, sondern **Item für
Item** gestreamt. So wächst die Liste sichtbar, während sie gefüllt wird — genau die
Wunschvorstellung des Nutzers.

1. **Collector:** Neue Methode, die in der Reihenfolge `TCP4 → TCP6 → UDP4 → UDP6`
   **pro Verbindung** einen Callback auslöst (oder `IAsyncEnumerable`):
   ```csharp
   public static IAsyncEnumerable<NetworkConnectionInfo> StreamOutgoingConnections(
       CancellationToken ct = default)
   ```
   `GetAllOutgoingConnections()` kann als dünne Schicht darüber erhalten bleiben
   (sammelt das Stream-Ergebnis ein), falls andernorts noch gebraucht.

2. **Service:** `BackgroundConnectionService` ruft den Stream auf und leitet jedes
   Item **sofort** weiter (neues Event):
   ```csharp
   public event EventHandler<NetworkConnectionInfo> OnConnectionAdded;
   ```
   Am Ende des Durchlaufs (nach dem letzten Item) ein Abschluss-Signal senden,
   damit das ViewModel Aufräumen/Diff-Abschluss machen kann.

3. **ViewModel — Diff-basierte inkrementelle Aktualisierung:**
   `ConnectionsViewModel` ersetzt `Clear()` + `Add()` durch einen Diff gegen die
   eintreffenden Items:
   - **Neu** (nicht in `_connections`): `Add()`.
   - **Verschwunden** (in `_connections`, nicht mehr im Stream): `Remove()`.
   - **Vorhanden**: State/Hostname ggf. aktualisieren (Item bleibt stehen → kein Flackern).

   **Identitätsschlüssel** pro Verbindung, z. B.
   `(Protocol, LocalAddress, LocalPort, RemoteAddress, RemotePort)`.
   Da der Collector bei jedem Poll **neue** Objekte erzeugt, darf nicht über
   Referenzgleichheit verglichen werden.

> **Effekt:** Beim Start erscheint die Liste Item für Item (statt > 1 Minute leer).
> Bei jedem 15-s-Poll flackert die Liste nicht mehr, sondern aktualisiert sich
> inkrementell.

---

### Schritt 6 *(Optional)* — Robustheit / Nebenbefunde

1. **`CanBlockViaHostFile` / `BlockViaHostFile`** rufen `RemoteAddress.GetHostName()`
   direkt auf (UI-Thread). Nach Schritt 1 ist `RemoteHostName` meist schon gesetzt —
   diese Methoden können `info.RemoteHostName` statt `GetHostName()` verwenden, um
   blockierende DNS-Calls auf dem UI-Thread zu vermeiden.
2. **Dangling-Task-Problem** (2.2 f) wird durch `Parallel.ForEachAsync` +
   `CancellationToken` in Schritt 2 behoben.
3. **Logging:** Kein Logfile vorhanden (`%LocalAppData%\wolfSYS\Tools\ConnectionMgr\logfiles\log.txt`
   existiert nicht). Serilog-Initialisierung prüfen, damit künftige Diagnosen
   nachvollziehbar sind.

---

## 5. Reihenfolge & Abhängigkeiten

```
Schritt 1 (INotifyPropertyChanged)   ──┐
                                       ├──> Schritt 4 (VM nimmt Hostnames an)
Schritt 2 (DNS entkoppeln)  ───────────┤
Schritt 3 (Service: Hintergrund-DNS) ──┘
                                       
Schritt 5 (Streaming)  – Pflicht, nach 1–4 (nutzt Diff-Ansatz)
Schritt 6 (Robustheit) – optional, jederzeit
```

**Minimal-lieferbar (behebt das >1-Minuten-Problem):** Schritte **1 + 2 + 3 + 4 + 5**.
Danach erscheint die Liste **sofort** und wächst **Item für Item** (IPs), Hostnames
füllen sich im Hintergrund.

---

## 6. Verifikation (nach Umsetzung)

1. `dotnet build Tools.ConnectionMgr.sln` — 0 Fehler.
2. App starten (admin). **Erwartung:** Liste erscheint **innerhalb < 1 s** mit IPs.
3. Hostnames erscheinen **nach und nach** (innerhalb weniger Sekunden bis ~10 s,
   abhängig von DNS-Geschwindigkeit); Zeilen aktualisieren sich **ohne** Neuladen.
4. UI bleibt **durchgehend bedienbar** (kein Freeze).
5. Manueller "Refresh"-Button funktioniert weiterhin.
6. Nach ~15 s (nächster Poll): Liste aktualisiert sich **ohne Flackern**
   (Diff-basiert, dank Schritt 5) bzw. bleibt stabil.
7. **Streaming-Sichtprüfung:** Bei vielen Verbindungen wächst die Liste sichtbar
   Item für Item (nicht alles auf einmal).
8. Gegenprobe: DNS bewusst verlangsamen (z. B. falscher DNS-Server) — die Liste muss
   **weiterhin sofort** erscheinen, nur die Hostnames laden langsamer nach.

---

## 7. Offene Punkte / Rückfragen (vor Umsetzung zu klären)

- [ ] Sollen alte Items bei einem Poll **entfernt** werden, wenn die Verbindung
      weg ist (aktuelles Verhalten: ja, durch `Clear()`)?
- [ ] DNS-Timeout pro Lookup: 2 s beibehalten oder anpassen?
- [ ] `PLAN.MD` nach Umsetzung löschen oder als Doku behalten?