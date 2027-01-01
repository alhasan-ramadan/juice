namespace Juice.Tests;

public class DeviceReadingTests
{
    static DeviceReading Reading(int? percent, ChargeState state = ChargeState.Discharging) =>
        new("maus", "Maus", "Funk", percent, state);

    [Theory]
    [InlineData(62, 63, 62)]   // Wackeln
    [InlineData(62, 64, 64)]
    [InlineData(62, 61, 61)]
    public void Beim_Entladen_bleibt_der_niedrigere_Nachbarwert(int shown, int measured, int expected) =>
        Assert.Equal(expected, Reading(measured).Steadied(Reading(shown)).Percent);

    [Fact]
    public void Beim_Laden_zaehlt_jeder_Punkt() =>
        Assert.Equal(63, Reading(63, ChargeState.Charging).Steadied(Reading(62, ChargeState.Charging)).Percent);

    [Fact]
    public void Ohne_Messwert_bleibt_es_ohne_Messwert() =>
        Assert.Null(Reading(null).Steadied(Reading(62)).Percent);
}
