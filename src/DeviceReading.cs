namespace Juice;

enum ChargeState { Unknown, Discharging, Charging, Full }

enum DeviceKind { Other, Mouse, Keyboard, Headset, Gamepad }

/// <summary>
/// Ein Messwert für ein Gerät. Percent ist null, wenn das Gerät keinen Akkustand liefert.
/// MeasuredAt ist gesetzt, wenn der Wert nicht gerade eben gemessen wurde (Keychron meldet nur beim Tippen).
/// </summary>
sealed record DeviceReading(string Id, string Name, string Source, int? Percent, ChargeState State, string? Note = null,
    DateTime? MeasuredAt = null, DeviceKind Kind = DeviceKind.Other)
{
    public string StateText => State switch
    {
        ChargeState.Discharging => "entlädt",
        ChargeState.Charging => "lädt",
        ChargeState.Full => "voll",
        _ => "",
    };

    /// <summary>
    /// Messwerte wackeln um einen Prozentpunkt. Beim Entladen bleibt deshalb der niedrigere Wert stehen,
    /// bis das Gerät lädt oder mindestens zwei Punkte höher meldet.
    /// </summary>
    public DeviceReading Steadied(DeviceReading previous) =>
        State == ChargeState.Discharging && previous.State == ChargeState.Discharging && Percent == previous.Percent + 1
            ? this with { Percent = previous.Percent }
            : this;
}

sealed record PollResult(List<DeviceReading> Readings, string? CorsairBlockedBy);
