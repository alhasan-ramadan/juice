using System.Runtime.InteropServices;

namespace Juice;

/// <summary>
/// Lässt sich von Windows melden, wenn ein HID-Gerät (USB oder Bluetooth) dazukommt oder verschwindet,
/// statt ständig danach zu suchen.
/// </summary>
sealed class DeviceWatcher : IDisposable
{
    const int CrSuccess = 0;
    const int ActionInterfaceArrival = 0, ActionInterfaceRemoval = 1;

    delegate int NotifyCallback(IntPtr notification, IntPtr context, int action, IntPtr eventData, int eventDataSize);

    // CM_NOTIFY_FILTER für Geräteschnittstellen; die Union dahinter ist so groß wie WCHAR[200].
    [StructLayout(LayoutKind.Sequential, Size = 416)]
    struct NotifyFilter
    {
        public int Size;
        public int Flags;
        public int FilterType;   // 0 = Geräteschnittstelle
        public int Reserved;
        public Guid InterfaceClass;
    }

    [DllImport("cfgmgr32.dll")]
    static extern int CM_Register_Notification(ref NotifyFilter filter, IntPtr context, NotifyCallback callback, out IntPtr notification);

    [DllImport("cfgmgr32.dll")]
    static extern int CM_Unregister_Notification(IntPtr notification);

    readonly Action changed;
    // Als Feld, damit der Garbage Collector den Rückruf nicht abräumt, solange Windows ihn kennt.
    readonly NotifyCallback callback;
    IntPtr notification;

    /// <param name="changed">Wird in einem Thread von Windows aufgerufen, beim Verbinden oft mehrmals kurz nacheinander.</param>
    public DeviceWatcher(Action changed)
    {
        this.changed = changed;
        callback = OnNotify;
        var filter = new NotifyFilter { Size = Marshal.SizeOf<NotifyFilter>(), InterfaceClass = Native.HidInterface };
        int result = CM_Register_Notification(ref filter, IntPtr.Zero, callback, out notification);
        if (result != CrSuccess)
            Log.Write($"Gerätemeldungen nicht verfügbar (Fehler {result}), neue Geräte findet nur die regelmäßige Abfrage");
    }

    int OnNotify(IntPtr handle, IntPtr context, int action, IntPtr eventData, int eventDataSize)
    {
        try
        {
            if (action is ActionInterfaceArrival or ActionInterfaceRemoval)
                changed();
        }
        catch (Exception ex)
        {
            Log.Write($"Gerätemeldung: {ex.GetType().Name}: {ex.Message}");
        }
        return 0;
    }

    public void Dispose()
    {
        if (notification != IntPtr.Zero)
            CM_Unregister_Notification(notification);
        notification = IntPtr.Zero;
    }
}
