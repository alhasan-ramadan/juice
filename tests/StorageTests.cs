namespace Juice.Tests;

public class StorageTests
{
    [Fact]
    public void Schreiben_ersetzt_die_Datei_ohne_Reste()
    {
        var path = TestData.PathOf("a.json");
        Assert.True(DataFile.TryWrite(path, "ä1"));
        Assert.True(DataFile.TryWrite(path, "ä2"));
        Assert.Equal("ä2", File.ReadAllText(path));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void Gesperrte_Datei_bleibt_heil()
    {
        var path = TestData.PathOf("b.json");
        File.WriteAllText(path, "alt");
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.False(DataFile.TryWrite(path, "neu"));
        Assert.Equal("alt", File.ReadAllText(path));
    }

    [Fact]
    public void Einstellungen_ueberstehen_Speichern_und_Laden()
    {
        new Settings { FirstRunDone = true, Hidden = ["maus"] }.Save();
        var loaded = Settings.Load();
        Assert.True(loaded.FirstRunDone);
        Assert.Equal(["maus"], loaded.Hidden);
    }

    [Fact]
    public void Nur_fehlende_Einstellungen_gelten_als_erster_Start()
    {
        var path = TestData.PathOf("settings.json");
        File.WriteAllText(path, "{kaputt");
        Assert.True(Settings.Load().FirstRunDone);
        File.Delete(path);
        Assert.False(Settings.Load().FirstRunDone);
    }
}
