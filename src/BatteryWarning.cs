namespace Juice;

enum WarningLevel { None, Low, Critical }

/// <summary>Entscheidet, wann ein Gerät vor schwachem Akku warnt: bei jeder Schwelle einmal, bis es geladen wurde.</summary>
sealed class BatteryWarning(bool low = false, bool critical = false)
{
    public const int LowThreshold = 20;
    const int CriticalThreshold = 10;
    const int RearmAbove = 25;

    public bool WarnedLow { get; private set; } = low;
    public bool WarnedCritical { get; private set; } = critical;

    /// <summary>Nimmt einen Messwert auf und liefert die Warnung, die jetzt fällig ist.</summary>
    public WarningLevel Check(int percent, ChargeState state)
    {
        bool charging = state is ChargeState.Charging or ChargeState.Full;
        if (charging || percent > RearmAbove)
            WarnedLow = WarnedCritical = false;
        if (charging)
            return WarningLevel.None;

        if (percent <= CriticalThreshold && !WarnedCritical)
        {
            WarnedCritical = WarnedLow = true;
            return WarningLevel.Critical;
        }
        if (percent <= LowThreshold && !WarnedLow)
        {
            WarnedLow = true;
            return WarningLevel.Low;
        }
        return WarningLevel.None;
    }
}
