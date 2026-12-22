using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Serilog;

namespace BandwidthDesk.Core.Processes;

/// <summary>
/// Wraps IP Helper API (iphlpapi.dll) GetExtendedTcpTable / GetExtendedUdpTable.
/// Used to resolve a (protocol, localAddr, localPort) tuple to an owning PID.
///
/// The tables are snapshots, so the engine queries them on a cadence and caches results.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ConnectionTable
{
    private const int AF_INET = 2;
    private const int AF_INET6 = 23;

    private const int TCP_TABLE_OWNER_PID_ALL = 5;
    private const int UDP_TABLE_OWNER_PID = 1;
    private const uint ERROR_INSUFFICIENT_BUFFER = 122;

    // Room for about 2,700 IPv4 TCP connections, so an ordinary snapshot needs one call per table.
    private const int InitialTableBytes = 64 * 1024;
    private const int MaxReadAttempts = 5;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedUdpTable(IntPtr pUdpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID
    {
        public uint state;
        public uint localAddr;
        public uint localPort;   // high-word zero; low-word port (network byte order in the high byte of low word)
        public uint remoteAddr;
        public uint remotePort;
        public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_UDPROW_OWNER_PID
    {
        public uint localAddr;
        public uint localPort;
        public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCP6ROW_OWNER_PID
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] localAddr;
        public uint localScopeId;
        public uint localPort;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] remoteAddr;
        public uint remoteScopeId;
        public uint remotePort;
        public uint state;
        public uint owningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_UDP6ROW_OWNER_PID
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] localAddr;
        public uint localScopeId;
        public uint localPort;
        public uint owningPid;
    }

    public readonly record struct ConnectionKey(ProtocolType Protocol, IPAddress LocalAddress, int LocalPort);

    /// <summary>
    /// Snapshots current TCP+UDP IPv4 and IPv6 connections and returns a
    /// (protocol, local address, local port) -> PID map. Entries Windows lists without an owner are left out.
    /// </summary>
    public static Dictionary<ConnectionKey, int> Snapshot()
    {
        var map = new Dictionary<ConnectionKey, int>(256);
        try
        {
            ReadRows<MIB_TCPROW_OWNER_PID>(
                (IntPtr buffer, ref int size) => GetExtendedTcpTable(buffer, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0),
                row => Add(map, ProtocolType.Tcp, new IPAddress(row.localAddr), row.localPort, row.owningPid));
            ReadRows<MIB_UDPROW_OWNER_PID>(
                (IntPtr buffer, ref int size) => GetExtendedUdpTable(buffer, ref size, false, AF_INET, UDP_TABLE_OWNER_PID, 0),
                row => Add(map, ProtocolType.Udp, new IPAddress(row.localAddr), row.localPort, row.owningPid));
            ReadRows<MIB_TCP6ROW_OWNER_PID>(
                (IntPtr buffer, ref int size) => GetExtendedTcpTable(buffer, ref size, false, AF_INET6, TCP_TABLE_OWNER_PID_ALL, 0),
                row => Add(map, ProtocolType.Tcp, new IPAddress(row.localAddr), row.localPort, row.owningPid));
            ReadRows<MIB_UDP6ROW_OWNER_PID>(
                (IntPtr buffer, ref int size) => GetExtendedUdpTable(buffer, ref size, false, AF_INET6, UDP_TABLE_OWNER_PID, 0),
                row => Add(map, ProtocolType.Udp, new IPAddress(row.localAddr), row.localPort, row.owningPid));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to read connection table");
        }
        return map;
    }

    private static void Add(Dictionary<ConnectionKey, int> map, ProtocolType protocol, IPAddress address, uint port, uint owner)
    {
        // Closed connections in TIME_WAIT are listed with PID 0. A server's closed connections share its
        // port with the live ones, so recording them would hide the process that still owns the port.
        if (owner == 0) return;
        map[new ConnectionKey(protocol, address, NtoHsPort(port))] = (int)owner;
    }

    private delegate uint TableQuery(IntPtr buffer, ref int size);

    /// <summary>
    /// Reads one owner table. The table can grow while it is being read, so retry with the size Windows
    /// asks for instead of returning a snapshot that is missing every socket of that kind.
    /// </summary>
    private static void ReadRows<TRow>(TableQuery query, Action<TRow> add) where TRow : struct
    {
        int size = InitialTableBytes;
        for (int attempt = 0; attempt < MaxReadAttempts; attempt++)
        {
            int capacity = size;
            IntPtr buffer = Marshal.AllocHGlobal(capacity);
            try
            {
                uint error = query(buffer, ref size);
                if (error == ERROR_INSUFFICIENT_BUFFER)
                {
                    size = Math.Max(size, capacity) + InitialTableBytes;
                    continue;
                }
                if (error != 0) return;

                int count = Marshal.ReadInt32(buffer);
                int rowSize = Marshal.SizeOf<TRow>();
                for (int i = 0; i < count; i++)
                    add(Marshal.PtrToStructure<TRow>(IntPtr.Add(buffer, 4 + i * rowSize)));
                return;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    /// <summary>
    /// MIB rows store the port in the low 16 bits of a uint, in network byte order. Convert to host order.
    /// </summary>
    private static int NtoHsPort(uint port)
    {
        // Low byte = MSB of port, next byte = LSB.
        return ((int)(port & 0xFF) << 8) | (int)((port >> 8) & 0xFF);
    }
}
