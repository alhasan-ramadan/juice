using System.Text.Json;

namespace Juice.Tests;

public class BatteryHistoryTests
{
    const string Id = "maus";

    static BatteryHistory Load(params (double Hours, int Percent)[] samples)
    {
        var stored = new
        {
            Hours = samples[^1].Hours,
            Devices = new Dictionary<string, object> { [Id] = samples.Select(s => new { s.Hours, s.Percent }) },
        };
        File.WriteAllText(TestData.PathOf("verlauf.json"), JsonSerializer.Serialize(stored));
        return BatteryHistory.Load();
    }

    [Fact]
    public void Schaetzt_aus_dem_Verlauf() =>
        Assert.Equal(40, Load((0, 50), (10, 40)).Remaining(Id, 40)!.Value.TotalHours, 3);

    [Fact]
    public void Wertet_nur_etwa_die_letzten_24_Stunden() =>
        // 100 Stunden fast ohne Verbrauch, danach 1 Punkt pro Stunde.
        Assert.Equal(66, Load((0, 100), (100, 90), (124, 66)).Remaining(Id, 66)!.Value.TotalHours, 3);

    [Fact]
    public void Schaut_bei_sparsamen_Geraeten_weiter_zurueck() =>
        Assert.Equal(4400, Load((0, 90), (50, 89), (100, 88)).Remaining(Id, 88)!.Value.TotalHours, 3);

    [Fact]
    public void Schaetzt_nicht_bei_zu_kurzer_Messung() =>
        Assert.Null(Load((0, 50), (0.5, 40)).Remaining(Id, 40));

    [Fact]
    public void Schaetzt_nicht_bei_zu_wenig_Verbrauch() =>
        Assert.Null(Load((0, 50), (10, 49)).Remaining(Id, 49));

    [Fact]
    public void Unbekanntes_Geraet_hat_keine_Schaetzung() =>
        Assert.Null(Load((0, 50), (10, 40)).Remaining("anderes", 40));

    [Theory]
    [InlineData(40, true)]     // lädt
    [InlineData(45, false)]    // Sprung um 5 Punkte: wurde zwischendurch geladen
    public void Laden_beginnt_die_Messung_neu(int percent, bool charging)
    {
        var history = Load((0, 50), (10, 40));
        history.Add(Id, percent, charging);
        Assert.Null(history.Remaining(Id, percent));
    }

    [Fact]
    public void Kleines_Wackeln_behaelt_die_Messung()
    {
        var history = Load((0, 50), (10, 40));
        history.Add(Id, 41, charging: false);
        Assert.NotNull(history.Remaining(Id, 41));
    }

    [Fact]
    public void Kaputte_Datei_beginnt_leer()
    {
        File.WriteAllText(TestData.PathOf("verlauf.json"), "{kaputt");
        Assert.Null(BatteryHistory.Load().Remaining(Id, 40));
    }
}
