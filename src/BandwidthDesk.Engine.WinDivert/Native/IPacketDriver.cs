namespace BandwidthDesk.Engine.WinDivert.Native;

/// <summary>
/// The capture handle the engine receives packets from and reinjects them into. The app uses
/// <see cref="WinDivertDriver"/>. The regression checks supply an in-memory driver, because opening the
/// real one needs administrator rights and affects the whole machine.
/// </summary>
internal interface IPacketDriver
{
    /// <summary>Starts capturing. Throws when the driver is missing, blocked, or access is denied.</summary>
    void Open();

    /// <summary>Waits for the next captured packet. Returns false with the Win32 error on failure.</summary>
    bool Receive(byte[] buffer, out int length, ref WinDivertNative.Address address, out int error);

    /// <summary>Reinjects a packet. Returns false with the Win32 error on failure.</summary>
    bool Send(byte[] packet, int length, ref WinDivertNative.Address address, out int error);

    /// <summary>Stops capturing and ends a waiting <see cref="Receive"/>. Packets can still be sent.</summary>
    void StopReceiving();

    /// <summary>Closes the handle, which returns the network to normal. Safe to call more than once.</summary>
    void Close();
}
