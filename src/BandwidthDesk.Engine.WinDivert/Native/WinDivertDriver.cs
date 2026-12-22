using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Serilog;

namespace BandwidthDesk.Engine.WinDivert.Native;

/// <summary>Captures IPv4/IPv6 TCP and UDP traffic at the WinDivert network layer.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WinDivertDriver : IPacketDriver
{
    private const string CaptureFilter = "(ip or ipv6) and (tcp or udp)";

    private IntPtr _handle = WinDivertNative.InvalidHandle;

    public void Open()
    {
        var handle = WinDivertNative.WinDivertOpen(
            CaptureFilter,
            WinDivertNative.Layer.Network,
            priority: 0,
            WinDivertNative.Flag.None);
        if (handle == WinDivertNative.InvalidHandle)
            throw new InvalidOperationException(DescribeOpenError(Marshal.GetLastWin32Error()));

        Volatile.Write(ref _handle, handle);
        SetParamOrLog(handle, WinDivertNative.Param.QueueLength, 8192);
        SetParamOrLog(handle, WinDivertNative.Param.QueueTime, 2000);
        SetParamOrLog(handle, WinDivertNative.Param.QueueSize, 33554432);
    }

    public bool Receive(byte[] buffer, out int length, ref WinDivertNative.Address address, out int error)
    {
        bool ok = WinDivertNative.WinDivertRecv(Volatile.Read(ref _handle), buffer, (uint)buffer.Length, out uint read, ref address);
        error = ok ? 0 : Marshal.GetLastWin32Error();
        length = (int)read;
        return ok;
    }

    public bool Send(byte[] packet, int length, ref WinDivertNative.Address address, out int error)
    {
        bool ok = WinDivertNative.WinDivertSend(Volatile.Read(ref _handle), packet, (uint)length, out _, ref address);
        error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    public void StopReceiving()
    {
        var handle = Volatile.Read(ref _handle);
        if (handle != WinDivertNative.InvalidHandle)
            WinDivertNative.WinDivertShutdown(handle, WinDivertNative.ShutdownHow.Recv);
    }

    public void Close()
    {
        var handle = Interlocked.Exchange(ref _handle, WinDivertNative.InvalidHandle);
        if (handle == WinDivertNative.InvalidHandle) return;
        try
        {
            WinDivertNative.WinDivertShutdown(handle, WinDivertNative.ShutdownHow.Send);
            WinDivertNative.WinDivertClose(handle);
        }
        catch (Exception ex) { Log.Warning(ex, "WinDivertClose threw"); }
    }

    /// <summary>Turns the errors WinDivert documents for opening a handle into something the user can act on.</summary>
    internal static string DescribeOpenError(int error) => error switch
    {
        2 or 3 => $"WinDivert64.sys was not found. Place it next to BandwidthDesk.exe. (Windows error {error})",
        5 => $"Windows denied access to the WinDivert driver. Run BandwidthDesk as administrator. (Windows error {error})",
        577 => $"Windows rejected the signature on WinDivert64.sys. Replace it with the file from an official WinDivert release. (Windows error {error})",
        654 => $"Another program has loaded a different WinDivert version. Close it or restart Windows. (Windows error {error})",
        1275 => $"Windows or security software blocked the WinDivert driver. Check the items your security software has blocked. (Windows error {error})",
        1753 => $"The Base Filtering Engine service is off. Turn it on in Windows Services. (Windows error {error})",
        _ => $"The WinDivert driver could not be opened. Check that WinDivert.dll and WinDivert64.sys are next to BandwidthDesk.exe. (Windows error {error})",
    };

    private static void SetParamOrLog(IntPtr handle, WinDivertNative.Param param, ulong value)
    {
        if (WinDivertNative.WinDivertSetParam(handle, param, value))
            return;

        int err = Marshal.GetLastWin32Error();
        Log.Warning("WinDivertSetParam failed; param={Param} value={Value} err={Err}", param, value, err);
    }
}
