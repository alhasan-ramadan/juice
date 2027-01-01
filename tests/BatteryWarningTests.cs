namespace Juice.Tests;

public class BatteryWarningTests
{
    static WarningLevel[] Run(BatteryWarning warning, params int[] percents) =>
        percents.Select(p => warning.Check(p, ChargeState.Discharging)).ToArray();

    [Fact]
    public void Warnt_bei_jeder_Schwelle_einmal() =>
        Assert.Equal([WarningLevel.None, WarningLevel.Low, WarningLevel.None, WarningLevel.Critical, WarningLevel.None],
            Run(new(), 21, 20, 11, 10, 9));

    [Fact]
    public void Faellt_der_Akku_gleich_unter_10_kommt_nur_die_kritische_Warnung() =>
        Assert.Equal([WarningLevel.Critical, WarningLevel.None], Run(new(), 8, 15));

    [Fact]
    public void Wackeln_um_die_Schwelle_warnt_nicht_erneut() =>
        Assert.Equal([WarningLevel.Low, WarningLevel.None, WarningLevel.None], Run(new(), 20, 25, 20));

    [Fact]
    public void Ueber_25_Prozent_ist_die_Warnung_wieder_scharf() =>
        Assert.Equal([WarningLevel.Low, WarningLevel.None, WarningLevel.Low], Run(new(), 20, 26, 20));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Laden_warnt_nicht_und_macht_die_Warnung_wieder_scharf(bool full)
    {
        var warning = new BatteryWarning(low: true, critical: true);
        Assert.Equal(WarningLevel.None, warning.Check(5, full ? ChargeState.Full : ChargeState.Charging));
        Assert.Equal(WarningLevel.Critical, warning.Check(5, ChargeState.Discharging));
    }

    [Fact]
    public void Gemerkte_Warnung_wiederholt_sich_nach_einem_Neustart_nicht() =>
        Assert.Equal([WarningLevel.None, WarningLevel.Critical], Run(new(low: true), 18, 10));
}
