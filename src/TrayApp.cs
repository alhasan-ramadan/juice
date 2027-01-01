using System.Text.Json;
using Microsoft.Win32;

namespace Juice;

/// <summary>
/// Ein Taskleisten-Symbol pro Gerät mit Akkustand. Alle Symbole teilen sich ein Menü.
/// Gibt es kein sichtbares Gerät, hält ein Platzhalter-Symbol das Menü erreichbar.
/// </summary>
sealed class TrayApp : ApplicationContext
{
    static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    // Nach einer Gerätemeldung kurz warten, weil Windows meist mehrere schickt, und später noch einmal
    // nachsehen, falls das Gerät beim ersten Mal noch nicht bereit war.
    const int DeviceDelay = 1_000, DeviceRetryDelay = 5_000;
    static readonly TimeSpan SaveInterval = TimeSpan.FromMinutes(15);

    readonly Settings settings = Settings.Load();
    readonly BatteryHistory history = BatteryHistory.Load();
    readonly ContextMenuStrip menu = new();
    readonly System.Windows.Forms.Timer timer = new() { Interval = (int)Interval.TotalMilliseconds };
    readonly System.Windows.Forms.Timer deviceTimer = new();
    readonly DeviceWatcher deviceWatcher;
    readonly NotifyIcon placeholder;
    readonly Dictionary<string, Slot> slots = [];
    List<DeviceReading> withoutBattery = [];
    string? corsairBlockedBy;
    string savedState = "", savedValues = "";
    long savedAt;
    bool polling, pollAgain, installing;
    DateTime lastUpdateAttempt;

    static readonly string StateFile = Path.Combine(Settings.Folder, "letzte-werte.json");

    /// <summary>Letzter Stand eines Geräts, damit es nach einem Neustart gleich (grau) wieder da ist.</summary>
    sealed record SavedReading(string Id, string Name, string Source, int Percent, ChargeState State, DateTime MeasuredAt,
        DeviceKind Kind = DeviceKind.Other, bool WarnedLow = false, bool WarnedCritical = false);

    sealed class Slot(NotifyIcon icon, DeviceReading reading)
    {
        public NotifyIcon Icon { get; } = icon;
        public DeviceReading Reading { get; set; } = reading;
        public DateTime Updated { get; set; } = DateTime.Now;
        public string? StaleNote { get; set; }
        public string? RenderedKey { get; set; }
        public BatteryWarning Warning { get; init; } = new();
    }

    public TrayApp()
    {
        if (!settings.FirstRunDone)
        {
            Autostart.Set(true);
            settings.FirstRunDone = true;
            settings.Save();
        }
        else
        {
            Autostart.MigrateFromRunKey();
        }

        menu.Opening += (_, _) => BuildMenu();

        placeholder = NewIcon();
        placeholder.Icon = IconRenderer.Render(null, IconTone.Stale, DeviceKind.Other);
        placeholder.Text = "JUICE: suche Geräte …";
        placeholder.Visible = true;
        history.Forget(CorsairBragi.IsReceiverId);
        RestoreSlots();

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        timer.Tick += async (_, _) =>
        {
            history.Tick();
            await RefreshAsync();
            await CheckForUpdateAsync();
        };
        timer.Start();

        // Keychron und Corsair melden sich von selbst: neue Werte sofort anzeigen.
        var ui = SynchronizationContext.Current;
        KeychronCodes.Changed += () => ui?.Post(async _ => await RefreshAsync(), null);
        CorsairBragi.Changed += () => ui?.Post(async _ => await RefreshAsync(), null);

        // Neue und entfernte Geräte meldet Windows. Die Abfrage startet dann auch fehlende Lese-Threads.
        deviceTimer.Tick += async (_, _) =>
        {
            if (deviceTimer.Interval == DeviceDelay)
                deviceTimer.Interval = DeviceRetryDelay;
            else
                deviceTimer.Stop();
            await RefreshAsync();
        };
        deviceWatcher = new DeviceWatcher(() => ui?.Post(_ => RefreshSoon(), null));
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        var firstPoll = new System.Windows.Forms.Timer { Interval = 300 };
        firstPoll.Tick += async (_, _) =>
        {
            firstPoll.Dispose();
            await RefreshAsync();
        };
        firstPoll.Start();
    }

    NotifyIcon NewIcon()
    {
        var icon = new NotifyIcon { ContextMenuStrip = menu };
        icon.MouseClick += async (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
                await RefreshAsync();
        };
        return icon;
    }

    /// <summary>Nach einer Geräteänderung abfragen; weitere Meldungen schieben die Abfrage auf.</summary>
    void RefreshSoon()
    {
        deviceTimer.Stop();
        deviceTimer.Interval = DeviceDelay;
        deviceTimer.Start();
    }

    void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        // Im Ruhezustand können Verbindungen abreißen, ohne dass Windows die Geräte neu meldet.
        if (e.Mode == PowerModes.Resume)
            RefreshSoon();
    }

    async Task RefreshAsync()
    {
        // Kommt während einer Abfrage ein neuer Wert an, danach gleich noch einmal abfragen.
        if (polling)
        {
            pollAgain = true;
            return;
        }
        polling = true;
        try
        {
            do
            {
                pollAgain = false;
                try
                {
                    Apply(await Task.Run(Poller.Poll));
                }
                catch (Exception ex)
                {
                    Log.Write($"Abfrage fehlgeschlagen: {ex}");
                }
            }
            while (pollAgain);
        }
        finally
        {
            polling = false;
        }
    }

    void Apply(PollResult result)
    {
        if (result.CorsairBlockedBy != corsairBlockedBy)
            Log.Write(result.CorsairBlockedBy is null ? "Corsair-Abfrage aktiv" : $"Corsair pausiert: {result.CorsairBlockedBy} läuft");
        corsairBlockedBy = result.CorsairBlockedBy;

        var seen = new HashSet<string>();
        withoutBattery = [];
        foreach (var measured in result.Readings)
        {
            var reading = slots.TryGetValue(measured.Id, out var shown) ? measured.Steadied(shown.Reading) : measured;
            if (reading.Percent is null)
            {
                if (slots.TryGetValue(reading.Id, out var known))
                {
                    known.StaleNote = reading.Note;
                    seen.Add(reading.Id);
                }
                else
                {
                    withoutBattery.Add(reading);
                }
                continue;
            }

            seen.Add(reading.Id);
            if (!slots.TryGetValue(reading.Id, out var slot))
            {
                slot = new Slot(NewIcon(), reading);
                slots[reading.Id] = slot;
                Log.Write($"Gerät gefunden: {reading.Name} ({reading.Source}), {reading.Percent} % {reading.StateText}");
            }
            else if (slot.Reading.Percent != reading.Percent || slot.Reading.State != reading.State)
            {
                Log.Write($"{reading.Name}: {reading.Percent} % {reading.StateText}");
            }
            slot.Reading = reading;
            slot.Updated = reading.MeasuredAt ?? DateTime.Now;
            slot.StaleNote = null;
            history.Add(reading.Id, reading.Percent.Value, reading.State is ChargeState.Charging or ChargeState.Full);
            CheckWarnings(slot);
        }
        history.Save();

        foreach (var (id, slot) in slots)
        {
            if (seen.Contains(id))
                continue;
            slot.StaleNote = id.StartsWith("corsair-") && corsairBlockedBy is not null
                ? $"pausiert, solange {corsairBlockedBy} läuft"
                : "nicht verbunden";
        }

        foreach (var slot in slots.Values)
            Draw(slot);
        UpdatePlaceholder();
        SaveSlots();
    }

    void Draw(Slot slot, bool force = false)
    {
        var reading = slot.Reading;
        var tone = slot.StaleNote is not null ? IconTone.Stale
            : reading.State is ChargeState.Charging or ChargeState.Full ? IconTone.Charging
            : reading.Percent <= BatteryWarning.LowThreshold ? IconTone.Low
            : IconTone.Normal;

        // Symbol nur neu zeichnen, wenn sich Zahl oder Farbe geändert hat.
        string key = $"{reading.Percent}|{tone}|{reading.Kind}";
        if (force || slot.RenderedKey != key)
        {
            var previous = slot.Icon.Icon;
            slot.Icon.Icon = IconRenderer.Render(reading.Percent, tone, reading.Kind);
            previous?.Dispose();
            slot.RenderedKey = key;
        }
        slot.Icon.Text = Truncate(Describe(slot), 127);
        slot.Icon.Visible = !settings.Hidden.Contains(reading.Id);
    }

    void RestoreSlots()
    {
        try
        {
            if (!File.Exists(StateFile) || JsonSerializer.Deserialize<List<SavedReading>>(File.ReadAllText(StateFile)) is not { } saved)
                return;
            // Ältere Versionen konnten den Corsair-Empfänger selbst als Gerät speichern.
            foreach (var s in saved.Where(s => !CorsairBragi.IsReceiverId(s.Id)))
            {
                var slot = new Slot(NewIcon(), new DeviceReading(s.Id, s.Name, s.Source, s.Percent, s.State, Kind: s.Kind))
                {
                    Updated = s.MeasuredAt,
                    StaleNote = "noch keine neue Messung",
                    Warning = new BatteryWarning(s.WarnedLow, s.WarnedCritical),
                };
                slots[s.Id] = slot;
                Draw(slot);
            }
            UpdatePlaceholder();
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            Log.Write($"Letzte Werte nicht lesbar: {ex.Message}");
        }
    }

    /// <summary>Speichert neue Werte sofort. Hat sich nur die Messzeit geändert, reicht alle 15 Minuten und beim Beenden.</summary>
    void SaveSlots(bool force = false)
    {
        var readings = slots.Values
            .Where(s => s.Reading.Percent is not null)
            .Select(s => new SavedReading(s.Reading.Id, s.Reading.Name, s.Reading.Source, s.Reading.Percent!.Value, s.Reading.State, s.Updated, s.Reading.Kind,
                s.Warning.WarnedLow, s.Warning.WarnedCritical))
            .OrderBy(s => s.Id).ToList();
        var state = JsonSerializer.Serialize(readings);
        var values = JsonSerializer.Serialize(readings.Select(r => r with { MeasuredAt = default }));
        bool due = force || values != savedValues || Environment.TickCount64 - savedAt >= SaveInterval.TotalMilliseconds;
        if (!due || state == savedState)
            return;
        if (DataFile.TryWrite(StateFile, state))
            (savedState, savedValues, savedAt) = (state, values, Environment.TickCount64);
    }

    string Describe(Slot slot)
    {
        var reading = slot.Reading;
        string state = reading.StateText.Length > 0 ? $", {reading.StateText}" : "";
        string remaining = RemainingText(slot) is { } text ? $"\n{text}" : "";
        string status = slot.StaleNote is null
            ? $"Stand {TimeText(slot.Updated)}"
            : $"{slot.StaleNote}, zuletzt {TimeText(slot.Updated)}";
        return $"{reading.Name}\n{reading.Percent} %{state}{remaining}\n{status}";
    }

    /// <summary>Uhrzeit, bei Werten von früheren Tagen mit Datum.</summary>
    static string TimeText(DateTime at) => at.ToString(at.Date == DateTime.Today ? "HH:mm" : "dd.MM. HH:mm");

    /// <summary>Geschätzte Restlaufzeit bei laufendem PC; nur beim Entladen. Bis genug Verlauf da ist, sagt sie das.</summary>
    string? RemainingText(Slot slot)
    {
        var reading = slot.Reading;
        if (reading.Percent is not int percent || reading.State is ChargeState.Charging or ChargeState.Full)
            return null;
        return history.Remaining(reading.Id, percent) is { } remaining
            ? BatteryHistory.Describe(remaining)
            : "Restlaufzeit wird noch gemessen";
    }

    void UpdatePlaceholder()
    {
        placeholder.Visible = !slots.Values.Any(s => s.Icon.Visible);
        placeholder.Text = Truncate(
            slots.Count > 0 ? "JUICE: alle Geräte ausgeblendet"
            : corsairBlockedBy is not null ? $"JUICE: Corsair pausiert, solange {corsairBlockedBy} läuft"
            : "JUICE: kein Gerät mit Akkustand gefunden", 127);
    }

    void CheckWarnings(Slot slot)
    {
        var reading = slot.Reading;
        if (reading.Percent is not int percent)
            return;

        switch (slot.Warning.Check(percent, reading.State))
        {
            case WarningLevel.Critical:
                Notify(slot, $"{reading.Name}: nur noch {percent} %", "Bitte bald aufladen.", ToolTipIcon.Warning);
                break;
            case WarningLevel.Low:
                Notify(slot, $"{reading.Name}: Akku bei {percent} %", "Der Akku wird schwach.", ToolTipIcon.Info);
                break;
        }
    }

    /// <summary>Höchstens einmal am Tag nachsehen; ohne Netz frühestens nach einer Stunde wieder.</summary>
    async Task CheckForUpdateAsync()
    {
        var now = DateTime.Now;
        if (!settings.CheckForUpdates || (now - settings.LastUpdateCheck).Duration() < Updater.CheckInterval
            || (now - lastUpdateAttempt).Duration() < TimeSpan.FromHours(1))
            return;
        lastUpdateAttempt = now;
        try
        {
            string version = (await Updater.LatestAsync()).Version.ToString();
            (settings.LastUpdateCheck, settings.LatestVersion) = (now, version);
            if (Updater.IsNewer(version) && settings.AnnouncedVersion != version)
            {
                settings.AnnouncedVersion = version;
                Log.Write($"Neue Version {version}");
                ShowBalloon($"JUICE {version} ist da", $"Zum Installieren: Rechtsklick auf JUICE › „Version {version} installieren“.", ToolTipIcon.Info);
            }
            settings.Save();
        }
        catch (Exception ex)
        {
            Log.Write($"Suche nach Updates: {ex.Message}");
        }
    }

    /// <summary>Nur nach einem Klick: neue Version laden, austauschen und neu starten.</summary>
    async Task InstallUpdateAsync()
    {
        if (installing)
            return;
        installing = true;
        try
        {
            var release = await Updater.LatestAsync();
            await Updater.InstallAsync(release);
            Log.Write($"Version {release.Version} installiert");
            Updater.StartNew();
            ExitThread();
        }
        catch (Exception ex)
        {
            Log.Write($"Update fehlgeschlagen: {ex}");
            ShowBalloon("Update fehlgeschlagen", $"{ex.Message} JUICE läuft unverändert weiter.", ToolTipIcon.Warning);
        }
        finally
        {
            installing = false;
        }
    }

    void AddUpdateItems()
    {
        if (Updater.IsNewer(settings.LatestVersion))
            menu.Items.Add(new ToolStripMenuItem(installing ? "Update wird installiert …" : $"Version {settings.LatestVersion} installieren",
                null, async (_, _) => await InstallUpdateAsync()) { Enabled = !installing });
        var check = new ToolStripMenuItem("Neue Versionen melden") { Checked = settings.CheckForUpdates };
        check.Click += (_, _) =>
        {
            settings.CheckForUpdates = !settings.CheckForUpdates;
            settings.Save();
        };
        menu.Items.Add(check);
    }

    void ShowBalloon(string title, string text, ToolTipIcon icon) =>
        (slots.Values.FirstOrDefault(s => s.Icon.Visible)?.Icon ?? placeholder).ShowBalloonTip(10_000, title, text, icon);

    void Notify(Slot slot, string title, string text, ToolTipIcon icon)
    {
        // Die Meldung braucht ein sichtbares Symbol; ausgeblendete Geräte melden sich über ein anderes.
        var target = slot.Icon.Visible ? slot.Icon
            : slots.Values.FirstOrDefault(s => s.Icon.Visible)?.Icon ?? placeholder;
        if (!target.Visible)
            target = placeholder;
        placeholder.Visible |= target == placeholder;
        target.ShowBalloonTip(10_000, title, text, icon);
        Log.Write($"Warnung: {title}");
    }

    void BuildMenu()
    {
        foreach (var item in menu.Items.Cast<ToolStripItem>().ToList())
            item.Dispose();
        menu.Items.Clear();

        foreach (var slot in slots.Values.OrderBy(s => s.Reading.Name))
        {
            var reading = slot.Reading;
            string state = reading.StateText.Length > 0 ? $" ({reading.StateText})" : "";
            string note = slot.StaleNote is null ? "" : $", {slot.StaleNote}";
            string remaining = RemainingText(slot) is { } text ? $", {text}" : "";
            var item = new ToolStripMenuItem($"{reading.Name}: {reading.Percent} %{state}{remaining}{note}")
            {
                Checked = !settings.Hidden.Contains(reading.Id),
                ToolTipText = "Symbol in der Taskleiste ein- oder ausblenden",
            };
            item.Click += (_, _) => ToggleHidden(reading.Id);
            menu.Items.Add(item);
        }
        foreach (var reading in withoutBattery.OrderBy(r => r.Name))
            menu.Items.Add(new ToolStripMenuItem($"{reading.Name}: {reading.Note}") { Enabled = false });
        if (slots.Count == 0 && withoutBattery.Count == 0)
            menu.Items.Add(new ToolStripMenuItem("Kein Gerät gefunden") { Enabled = false });
        if (corsairBlockedBy is not null)
            menu.Items.Add(new ToolStripMenuItem($"Corsair pausiert, solange {corsairBlockedBy} läuft") { Enabled = false });

        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Jetzt aktualisieren", null, async (_, _) => await RefreshAsync());
        var autostart = new ToolStripMenuItem("Mit Windows starten") { Checked = Autostart.IsEnabled };
        autostart.Click += (_, _) => Autostart.Set(!Autostart.IsEnabled);
        menu.Items.Add(autostart);
        AddUpdateItems();
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Beenden", null, (_, _) => ExitThread());
    }

    void ToggleHidden(string id)
    {
        if (!settings.Hidden.Remove(id))
            settings.Hidden.Add(id);
        settings.Save();
        if (slots.TryGetValue(id, out var slot))
            slot.Icon.Visible = !settings.Hidden.Contains(id);
        UpdatePlaceholder();
    }

    void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        // Hell/Dunkel der Taskleiste geändert: Symbole neu zeichnen.
        if (e.Category == UserPreferenceCategory.General)
            foreach (var slot in slots.Values)
                Draw(slot, force: true);
    }

    static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];

    protected override void ExitThreadCore()
    {
        timer.Stop();
        deviceWatcher.Dispose();
        deviceTimer.Stop();
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        history.Tick();
        history.Save();
        SaveSlots(force: true);
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        foreach (var slot in slots.Values)
        {
            slot.Icon.Visible = false;
            slot.Icon.Icon?.Dispose();
            slot.Icon.Dispose();
        }
        placeholder.Visible = false;
        placeholder.Icon?.Dispose();
        placeholder.Dispose();
        Log.Write("Beendet");
        base.ExitThreadCore();
    }
}
