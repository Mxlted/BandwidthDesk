using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using BandwidthDesk.Core.Models;
using BandwidthDesk.Core.Processes;
using BandwidthDesk.Core.Throttling;
using BandwidthDesk.Engine.WinDivert;
using BandwidthDesk.Engine.WinDivert.Native;

namespace BandwidthDesk.RegressionTests;

// Runs the real engine on an in-memory driver, so nothing is captured and administrator rights are not
// needed. Packets carry the port of a socket that this process owns, which is how the engine finds its rule.
internal static class EngineChecks
{
    public static void Run()
    {
        CheckOrder();
        CheckBacklogAndRelease();
        CheckIndependentDirections();
        CheckNewConnection();
        CheckUnchangedRules();
        Console.WriteLine("PASS packet order, bounded backlogs, released packets, new connections, and unrelated rule edits");
        CheckFailureAndRestart();
        CheckConnectionOwners();
        CheckProcessLookup();
        CheckRenamedProgram();
        Console.WriteLine("PASS capture failure and restart, driver messages, connection owners, process lookup, and renamed programs");
    }

    private static void CheckOrder()
    {
        // At 100 KB/s five packets fit the burst. The sixth waits, and its send is then held up.
        using var rig = new EngineRig(upload: 100 * 1024);
        rig.Driver.HoldSendOf(5);
        rig.Push(6);
        WaitFor(() => rig.Driver.IsHolding, "The sixth packet must be sent after a delay");
        Thread.Sleep(80); // The limit now allows another packet at once.
        rig.Push(1);
        Thread.Sleep(50);
        rig.Driver.HoldSendOf(null);
        WaitFor(() => rig.Driver.Sent.Length == 7, "Every packet within the limit must be sent");
        Check(IsOrdered(rig.Driver.Sent), "A packet that is due must not overtake one that is still being sent");
    }

    private static void CheckBacklogAndRelease()
    {
        using var rig = new EngineRig(upload: 1024);
        rig.Push(400);
        WaitFor(() => rig.Driver.Waiting == 0, "The engine must keep reading while packets wait");
        Check(rig.Driver.Sent.Length <= 2, "A 1 KB/s limit must hold back a burst");
        rig.Engine.UpdateRules([]);
        rig.Push(1);
        WaitFor(() => rig.Driver.Sent.LastOrDefault().Id == 400, "Removing a rule must release the packets it held");
        // One 1500-byte burst plus the smallest backlog of 128 KiB, in packets of 1000 bytes.
        Check(rig.Driver.Sent.Length is > 130 and < 140, "Only a limited backlog may wait for a rule");
        Check(IsOrdered(rig.Driver.Sent), "Released packets must keep their order");
    }

    private static void CheckIndependentDirections()
    {
        using var rig = new EngineRig(upload: 1024, download: 1024 * 1024);
        rig.Push(10_000, bytes: 100);
        rig.Push(100, outbound: false);
        WaitFor(() => rig.Driver.Sent.Count(p => !p.Outbound) == 100, "A flood under one limit must not cost another its packets");
    }

    private static void CheckNewConnection()
    {
        using var rig = new EngineRig(upload: 1024);
        Thread.Sleep(50);
        using var late = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        rig.Push(50, socket: late);
        WaitFor(() => rig.Driver.Waiting == 0, "The engine must read packets of a new connection");
        Check(rig.Driver.Sent.Length <= 2, "A new connection must be limited from its first packet");
    }

    private static void CheckUnchangedRules()
    {
        int pid = Environment.ProcessId;
        var rule = EngineRig.Rule(upload: 1024);
        var other = new BandwidthRule { MatchValue = "other", UploadBytesPerSecond = 1024 };
        var first = CompiledRules.Build([rule, other]);
        other.UploadBytesPerSecond = 2048;
        var second = CompiledRules.Build([other, rule], first);
        Check(second.MatchByPid(pid) == first.MatchByPid(pid), "Editing or moving another rule must not restart this limit");
        foreach (var change in new Action<BandwidthRule>[]
                 {
                     r => r.UploadBytesPerSecond = 4096,
                     r => r.DownloadBytesPerSecond = 4096,
                     r => r.ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(1),
                     r => (r.MatchKind, r.MatchValue) = (RuleMatchKind.ExecutablePath, Environment.ProcessPath!),
                 })
        {
            var edited = rule.Copy();
            change(edited);
            var state = CompiledRules.Build([edited], first).MatchByPid(pid);
            Check(state is not null && state != first.MatchByPid(pid), "An edited rule must take effect");
        }
    }

    private static void CheckFailureAndRestart()
    {
        using var rig = new EngineRig(upload: 1024 * 1024);
        rig.Driver.FailReceive(87, times: 1);
        rig.Push(1);
        WaitFor(() => rig.Driver.Sent.Length == 1, "One failed read must not stop the engine");
        rig.Driver.FailReceive(6);
        WaitFor(() => rig.Engine.Status == EngineStatus.Faulted, "A dead capture handle must be reported");
        Check(!rig.Driver.IsOpen, "A failed engine must close its handle, or Windows keeps diverting traffic to it");
        rig.Engine.Start();
        rig.Push(1);
        WaitFor(() => rig.Driver.Sent.Length == 1 && rig.Engine.Status == EngineStatus.Running, "The engine must restart after a failure");
        rig.Engine.Stop();
        Check(!rig.Driver.IsOpen && rig.Engine.Status == EngineStatus.Stopped, "Stopping must close the handle");

        foreach (int error in new[] { 2, 5, 577, 654, 1275, 1753, 9999 })
            Check(WinDivertDriver.DescribeOpenError(error).Contains($"Windows error {error}"), "Driver messages must include the error code");
        Check(WinDivertDriver.DescribeOpenError(5).Contains("administrator"), "Denied access must say what to do");
    }

    private static void CheckConnectionOwners()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        for (int i = 0; i < 5; i++)
        {
            // Closing the server side first leaves its port in TIME_WAIT, which Windows lists with PID 0.
            using var client = new TcpClient();
            client.Connect(endpoint);
            listener.AcceptTcpClient().Close();
            client.GetStream().ReadByte();
        }
        var owners = ConnectionTable.Snapshot();
        Check(owners.GetValueOrDefault(new(ProtocolType.Tcp, endpoint.Address, endpoint.Port)) == Environment.ProcessId,
            "Closed connections must not hide the process that owns their port");
        Check(!owners.ContainsValue(0), "Entries without an owner must be left out");
    }

    private static void CheckProcessLookup()
    {
        Check(string.Equals(ProcessImage.GetPath(Environment.ProcessId), Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)
            && ProcessImage.GetPath(0) is null && ProcessImage.GetPath(int.MaxValue) is null,
            "Image paths must resolve for running processes only");
        var service = new ProcessService();
        var first = service.GetProcesses().Single(p => p.ProcessId == Environment.ProcessId);
        var second = service.GetProcesses().Single(p => p.ProcessId == Environment.ProcessId);
        Check(string.Equals(first.ExecutablePath, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)
            && first with { WorkingSetBytes = 0 } == second with { WorkingSetBytes = 0 },
            "A repeated scan must report the same details");
    }

    private static void CheckRenamedProgram()
    {
        // Programs that update themselves rename their own file and keep running.
        var original = Path.Combine(AppContext.BaseDirectory, $"renamed-{Environment.ProcessId}.exe");
        var renamed = Path.ChangeExtension(original, ".old.exe");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "BandwidthDesk.RegressionTests.exe"), original);
        using var program = Process.Start(new ProcessStartInfo(original, "--wait") { RedirectStandardInput = true, RedirectStandardOutput = true })!;
        try
        {
            program.StandardOutput.ReadLine();
            File.Move(original, renamed);
            var listed = new ProcessService().GetProcesses().Single(p => p.ProcessId == program.Id);
            foreach (var (kind, value) in new[] { (RuleMatchKind.ExecutableName, listed.Name), (RuleMatchKind.ExecutablePath, listed.ExecutablePath!) })
            {
                var rule = new BandwidthRule { MatchKind = kind, MatchValue = value, UploadBytesPerSecond = 1024 };
                Check(CompiledRules.Build([rule]).MatchByPid(program.Id) is not null,
                    $"An {kind} rule must keep matching a program that renames its file while running");
            }
        }
        finally
        {
            program.Kill();
            program.WaitForExit();
            File.Delete(original);
            File.Delete(renamed);
        }
    }

    private static bool IsOrdered(SentPacket[] packets) => packets.Zip(packets.Skip(1)).All(pair => pair.First.Id < pair.Second.Id);

    internal static void WaitFor(Func<bool> condition, string message)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Check(watch.Elapsed < TimeSpan.FromSeconds(5), message);
            Thread.Sleep(5);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private readonly record struct SentPacket(int Id, bool Outbound);

    private sealed class EngineRig : IDisposable
    {
        private readonly UdpClient _socket = new(new IPEndPoint(IPAddress.Loopback, 0));
        private int _nextId;

        public MemoryDriver Driver { get; } = new();
        public WinDivertThrottlingEngine Engine { get; }

        public EngineRig(long upload = 0, long download = 0)
        {
            Engine = new WinDivertThrottlingEngine(Driver);
            Engine.UpdateRules([Rule(upload, download)]);
            Engine.Start();
        }

        public static BandwidthRule Rule(long upload = 0, long download = 0) => new()
        {
            MatchKind = RuleMatchKind.ProcessId,
            MatchValue = Environment.ProcessId.ToString(),
            UploadBytesPerSecond = upload,
            DownloadBytesPerSecond = download,
        };

        /// <summary>Queues packets in the driver, numbered in order across the whole rig.</summary>
        public void Push(int count, bool outbound = true, int bytes = 1000, UdpClient? socket = null)
        {
            var local = (IPEndPoint)(socket ?? _socket).Client.LocalEndPoint!;
            var remote = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 443);
            var (source, destination) = outbound ? (local, remote) : (remote, local);
            for (int i = 0; i < count; i++)
            {
                var packet = new byte[bytes];
                packet[0] = 0x45; // IPv4 with a 20-byte header
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)bytes);
                packet[9] = (byte)ProtocolType.Udp;
                source.Address.TryWriteBytes(packet.AsSpan(12), out _);
                destination.Address.TryWriteBytes(packet.AsSpan(16), out _);
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(20), (ushort)source.Port);
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(22), (ushort)destination.Port);
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(24), (ushort)(bytes - 20));
                BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(28), _nextId++);
                Driver.Push(packet, outbound);
            }
        }

        public void Dispose()
        {
            Driver.HoldSendOf(null);
            Engine.Dispose();
            _socket.Dispose();
        }
    }

    private sealed class MemoryDriver : IPacketDriver
    {
        private const int ErrorNoData = 232;
        private const int ErrorInvalidHandle = 6;

        private readonly object _gate = new();
        private readonly Queue<(byte[] Packet, bool Outbound)> _incoming = new();
        private readonly List<SentPacket> _sent = new();
        private int _error = ErrorInvalidHandle;
        private int _errorsLeft = int.MaxValue;
        private int? _heldId;

        public bool IsOpen { get; private set; }
        public bool IsHolding { get; private set; }
        public int Waiting { get { lock (_gate) return _incoming.Count; } }
        public SentPacket[] Sent { get { lock (_gate) return _sent.ToArray(); } }

        public void Open()
        {
            lock (_gate)
            {
                _incoming.Clear();
                _sent.Clear();
                _error = 0;
                IsOpen = true;
            }
        }

        public void Push(byte[] packet, bool outbound)
        {
            lock (_gate)
            {
                _incoming.Enqueue((packet, outbound));
                Monitor.PulseAll(_gate);
            }
        }

        public void FailReceive(int error, int times = int.MaxValue)
        {
            lock (_gate)
            {
                (_error, _errorsLeft) = (error, times);
                Monitor.PulseAll(_gate);
            }
        }

        /// <summary>Keeps the send of one packet from finishing until another id, or null, is given.</summary>
        public void HoldSendOf(int? id)
        {
            lock (_gate)
            {
                _heldId = id;
                Monitor.PulseAll(_gate);
            }
        }

        public bool Receive(byte[] buffer, out int length, ref WinDivertNative.Address address, out int error)
        {
            lock (_gate)
            {
                while (_error == 0 && _incoming.Count == 0) Monitor.Wait(_gate);
                error = _error;
                length = 0;
                if (error != 0)
                {
                    if (--_errorsLeft == 0) _error = 0;
                    return false;
                }
                var (packet, outbound) = _incoming.Dequeue();
                packet.CopyTo(buffer, 0);
                length = packet.Length;
                address.Outbound = outbound;
                return true;
            }
        }

        public bool Send(byte[] packet, int length, ref WinDivertNative.Address address, out int error)
        {
            int id = BinaryPrimitives.ReadInt32BigEndian(packet.AsSpan(28));
            lock (_gate)
            {
                IsHolding = _heldId == id;
                while (_heldId == id) Monitor.Wait(_gate);
                error = IsOpen ? 0 : ErrorInvalidHandle;
                if (error == 0) _sent.Add(new(id, address.Outbound));
                return error == 0;
            }
        }

        public void StopReceiving() => FailReceive(ErrorNoData);

        public void Close()
        {
            FailReceive(ErrorInvalidHandle);
            lock (_gate) IsOpen = false;
        }
    }
}
