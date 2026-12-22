using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Threading;
using BandwidthDesk.Core.Models;
using BandwidthDesk.Core.Processes;
using BandwidthDesk.Core.Throttling;
using BandwidthDesk.Engine.WinDivert.Native;
using Serilog;

namespace BandwidthDesk.Engine.WinDivert;

/// <summary>
/// WinDivert-backed per-process bandwidth throttler.
///
/// Strategy:
///   1. Open a WinDivert handle at the Network layer for IPv4/IPv6 TCP and UDP traffic.
///   2. Worker thread: WinDivertRecv → parse headers → look up local port owner via IP Helper API
///      → find matching rule → reserve tokens from that rule's directional bucket.
///   3. If the packet is due now, reinject immediately. If it needs pacing, copy packet/address
///      metadata into a bounded delayed-send queue so unrelated traffic can continue flowing.
///   4. Packets of one process and direction always leave in arrival order, so a packet that is due
///      joins the queue while earlier ones are still in it.
///
/// This is the canonical user-mode approach on Windows. WinDivert ships a signed kernel
/// driver (WinDivert64.sys) which the DLL installs on first open. Admin rights required.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WinDivertThrottlingEngine : IThrottlingEngine
{
    private const int PacketBufferSize = 40 + 0xFFFF; // WINDIVERT_MTU_MAX: IPv6 header plus largest payload.
    private const int ConnectionSnapshotIntervalMilliseconds = 250;

    // Memory limits for the whole queue. Each rule's own backlog limit is well below them.
    private const int MaxDelayedPackets = 32768;
    private const long MaxDelayedBytes = 32L * 1024 * 1024;

    // Receive errors that mean the handle is finished: invalid handle, shut down, aborted.
    private static readonly int[] FatalReceiveErrors = [6, 232, 995];
    private const int MaxReceiveFailures = 20;
    private const int ReceiveRetryMilliseconds = 25;

    private readonly IPacketDriver _driver;
    private readonly object _gate = new();
    private readonly object _delayGate = new();
    private Thread? _worker;
    private Thread? _connTableWorker;
    private Thread? _throughputWorker;
    private Thread? _delayedSenderWorker;
    private CancellationTokenSource? _cts;
    private readonly PriorityQueue<DelayedPacket, DelayedPacketPriority> _delayedPackets = new();
    // Packets queued or being sent by the delayed sender, per process and direction.
    private readonly Dictionary<PacketFlow, WaitingPackets> _waiting = new();
    private long _delayedPacketBytes;
    private long _delayedSequence;
    private bool _acceptDelayedPackets;
    private bool _delayerStopRequested;
    private bool _delayerForceDrain;
    private long _lastDelayBackpressureLogTicks;

    // Active rule -> compiled state. Replaced atomically via Volatile.Write.
    private CompiledRules _compiled = CompiledRules.Empty;

    // Cached pid lookups. Refreshed periodically by _connTableWorker, and by the packet worker when it
    // meets a connection that is not listed yet.
    private readonly object _connGate = new();
    private Dictionary<ConnectionTable.ConnectionKey, int> _connSnapshot = new();
    private int _connSweep;

    // Packet worker only: endpoints already looked up again since the last periodic snapshot.
    private readonly HashSet<ConnectionTable.ConnectionKey> _rescannedEndpoints = new();
    private int _rescannedSweep;
    private long _nextRescanTicks;

    private EngineStatus _status = EngineStatus.Stopped;

    public WinDivertThrottlingEngine() : this(new WinDivertDriver()) { }

    internal WinDivertThrottlingEngine(IPacketDriver driver) => _driver = driver;

    public EngineStatus Status
    {
        get { lock (_gate) return _status; }
    }

    public event EventHandler<EngineStatusChangedEventArgs>? StatusChanged;
    public event EventHandler<EngineThroughputEventArgs>? Throughput;
    public event EventHandler<ProcessThroughputEventArgs>? ProcessThroughput;

    // Per-PID byte counters since the last emit. ConcurrentDictionary because the
    // worker thread mutates while the throughput emitter (also worker thread, but logically separate)
    // drains it. Reset to empty on each emit.
    private ConcurrentDictionary<int, ProcessCounters> _pidCounters = new();

    public void Start()
    {
        lock (_gate)
        {
            if (_status is EngineStatus.Running or EngineStatus.Starting)
                return;

            SetStatus(EngineStatus.Starting, "Opening WinDivert handle");

            try
            {
                _driver.Open();

                _cts = new CancellationTokenSource();
                var ct = _cts.Token;
                ResetDelayedQueueForStart();

                _delayedSenderWorker = StartThread("BandwidthDesk-DelayedSend", DelayedSendLoop);
                _worker = StartThread("BandwidthDesk-WinDivert", () => WorkerLoop(ct));
                _connTableWorker = StartThread("BandwidthDesk-ConnTable", () => ConnectionTableLoop(ct));
                _throughputWorker = StartThread("BandwidthDesk-Throughput", () => ThroughputLoop(ct));

                SetStatus(EngineStatus.Running, null);
                Log.Information("WinDivert engine started");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "WinDivert engine failed to start");
                Volatile.Write(ref _acceptDelayedPackets, false);
                _cts?.Cancel();
                RequestDelayedSenderStop(forceDrain: true);
                _delayedSenderWorker?.Join(TimeSpan.FromSeconds(1));
                _driver.Close();
                SetStatus(EngineStatus.Faulted, ex.Message);
                throw;
            }
        }
    }

    private static Thread StartThread(string name, Action body)
    {
        var thread = new Thread(() => body()) { Name = name, IsBackground = true };
        thread.Start();
        return thread;
    }

    public void Stop()
    {
        Thread? worker;
        Thread? conn;
        Thread? throughput;
        Thread? delayed;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (_status == EngineStatus.Stopped) return;
            cts = _cts;
            worker = _worker;
            conn = _connTableWorker;
            throughput = _throughputWorker;
            delayed = _delayedSenderWorker;
            _cts = null;
            _worker = null;
            _connTableWorker = null;
            _throughputWorker = null;
            _delayedSenderWorker = null;
        }

        try
        {
            Volatile.Write(ref _acceptDelayedPackets, false);
            cts?.Cancel();
            _driver.StopReceiving();

            worker?.Join(TimeSpan.FromSeconds(3));
            conn?.Join(TimeSpan.FromSeconds(2));
            throughput?.Join(TimeSpan.FromSeconds(2));
            RequestDelayedSenderStop(forceDrain: true);
            if (delayed is not null && !delayed.Join(TimeSpan.FromSeconds(3)))
            {
                Log.Warning("Delayed-send worker did not stop within the drain timeout; remaining packets may be dropped on close");
            }
        }
        finally
        {
            _driver.Close();
            cts?.Dispose();
            SetStatus(EngineStatus.Stopped, null);
            Log.Information("WinDivert engine stopped");
        }
    }

    public void UpdateRules(IReadOnlyList<BandwidthRule> rules)
    {
        var compiled = CompiledRules.Build(rules, Volatile.Read(ref _compiled));
        Volatile.Write(ref _compiled, compiled);
        ReleasePacketsFromChangedRules(compiled);
        Log.Information("Engine rules updated; count={Count}", rules.Count);
    }

    public void Dispose() => Stop();

    /// <summary>
    /// Fails open. While the handle stays open Windows keeps diverting traffic to it, so closing it is
    /// what returns the network to normal after a worker can no longer do its job.
    /// </summary>
    private void Fault(Exception ex)
    {
        Log.Error(ex, "Packet engine failed; closing the capture handle to restore normal traffic");
        _cts?.Cancel();
        RequestDelayedSenderStop(forceDrain: false);
        // A restart reuses the queue, so the old sender must be gone before the fault is reported.
        if (_delayedSenderWorker is { } sender && sender != Thread.CurrentThread)
            sender.Join(TimeSpan.FromSeconds(1));
        _driver.Close();
        SetStatus(EngineStatus.Faulted, ex.Message);
    }

    private void SetStatus(EngineStatus s, string? msg)
    {
        lock (_gate) _status = s;
        try { StatusChanged?.Invoke(this, new EngineStatusChangedEventArgs(s, msg)); }
        catch (Exception ex) { Log.Warning(ex, "StatusChanged handler threw"); }
    }

    private void ConnectionTableLoop(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                RefreshConnections();
                Interlocked.Increment(ref _connSweep);
                ct.WaitHandle.WaitOne(ConnectionSnapshotIntervalMilliseconds);
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) Log.Warning(ex, "Connection-table worker faulted");
        }
    }

    private Dictionary<ConnectionTable.ConnectionKey, int> RefreshConnections()
    {
        // Both callers publish under one lock so an older snapshot cannot replace a newer one.
        lock (_connGate)
        {
            var snapshot = ConnectionTable.Snapshot();
            Volatile.Write(ref _connSnapshot, snapshot);
            return snapshot;
        }
    }

    private void ThroughputLoop(CancellationToken ct)
    {
        try
        {
            long last = Stopwatch.GetTimestamp();
            while (!ct.WaitHandle.WaitOne(1000))
            {
                long now = Stopwatch.GetTimestamp();
                EmitThroughput(Stopwatch.GetElapsedTime(last, now).TotalSeconds);
                last = now;
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) Log.Warning(ex, "Throughput emitter faulted");
        }
    }

    private void WorkerLoop(CancellationToken ct)
    {
        try
        {
            // Pinned because the driver holds the address for as long as it waits for a packet.
            byte[] buffer = GC.AllocateUninitializedArray<byte>(PacketBufferSize, pinned: true);
            int receiveFailures = 0;
            while (!ct.IsCancellationRequested)
            {
                var addr = new WinDivertNative.Address();
                if (!_driver.Receive(buffer, out int length, ref addr, out int err))
                {
                    if (ct.IsCancellationRequested) break;
                    if (FatalReceiveErrors.Contains(err) || ++receiveFailures >= MaxReceiveFailures)
                        throw new IOException($"Packet capture stopped unexpectedly. (Windows error {err})");
                    Log.Warning("WinDivertRecv failed; err={Err}", err);
                    Thread.Sleep(ReceiveRetryMilliseconds);
                    continue;
                }

                receiveFailures = 0;
                if (length == 0)
                    continue;

                var parsed = PacketHeaders.Parse(buffer.AsSpan(0, length));
                var schedule = PacketSchedule.Untracked(Stopwatch.GetTimestamp());
                if (parsed.IsValid && !TrySchedule(parsed, addr.Outbound, out schedule))
                    continue;

                var enqueueResult = TryEnqueueDelayedPacket(buffer.AsSpan(0, length), addr, schedule);
                if (enqueueResult == DelayedEnqueueResult.Enqueued)
                    continue;

                if (enqueueResult == DelayedEnqueueResult.QueueFull)
                {
                    schedule.ReservationBucket?.Refund(schedule.Bytes);
                    continue;
                }

                if (!_driver.Send(buffer, length, ref addr, out err))
                    Log.Debug("WinDivertSend failed; err={Err} len={Len}", err, length);
                else
                    RecordSuccessfulPacket(schedule);
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) Fault(ex);
        }
    }

    private void ResetDelayedQueueForStart()
    {
        lock (_delayGate)
        {
            _delayedPackets.Clear();
            _waiting.Clear();
            _delayedPacketBytes = 0;
            _delayedSequence = 0;
            _acceptDelayedPackets = true;
            _delayerStopRequested = false;
            _delayerForceDrain = false;
            _lastDelayBackpressureLogTicks = 0;
        }
    }

    private void RequestDelayedSenderStop(bool forceDrain)
    {
        lock (_delayGate)
        {
            _acceptDelayedPackets = false;
            _delayerStopRequested = true;
            _delayerForceDrain = forceDrain;
            Monitor.PulseAll(_delayGate);
        }
    }

    private DelayedEnqueueResult TryEnqueueDelayedPacket(
        ReadOnlySpan<byte> packet,
        WinDivertNative.Address address,
        PacketSchedule schedule)
    {
        lock (_delayGate)
        {
            if (!_acceptDelayedPackets || _delayerStopRequested)
                return DelayedEnqueueResult.SendNow;

            bool hasEarlierPackets = _waiting.TryGetValue(schedule.Flow, out var waiting);
            if (!hasEarlierPackets && schedule.DueTicks <= Stopwatch.GetTimestamp())
                return DelayedEnqueueResult.SendNow;

            if (_delayedPackets.Count >= MaxDelayedPackets
                || _delayedPacketBytes + packet.Length > MaxDelayedBytes)
            {
                LogDelayBackpressure();
                return DelayedEnqueueResult.QueueFull;
            }

            if (waiting is null)
                _waiting[schedule.Flow] = waiting = new WaitingPackets();
            waiting.Count++;
            waiting.LastDueTicks = Math.Max(waiting.LastDueTicks, schedule.DueTicks);

            var priority = new DelayedPacketPriority(waiting.LastDueTicks, ++_delayedSequence);
            // The sender already wakes for the packet at the head, so only an earlier one needs to wake it.
            bool isNext = !_delayedPackets.TryPeek(out _, out var head) || priority.CompareTo(head) < 0;
            _delayedPackets.Enqueue(new DelayedPacket(packet.ToArray(), address, schedule), priority);
            _delayedPacketBytes += packet.Length;
            if (isNext) Monitor.PulseAll(_delayGate);
            return DelayedEnqueueResult.Enqueued;
        }
    }

    /// <summary>
    /// Packets already queued were paced by the old rules. Those whose process has since moved to another
    /// rule, or to none, are sent now instead of being held to a limit that no longer applies.
    /// </summary>
    private void ReleasePacketsFromChangedRules(CompiledRules compiled)
    {
        lock (_delayGate)
        {
            if (_delayedPackets.Count == 0) return;

            long now = Stopwatch.GetTimestamp();
            var packets = _delayedPackets.UnorderedItems.ToArray();
            Array.Sort(packets, static (a, b) => a.Priority.CompareTo(b.Priority));
            _delayedPackets.Clear();
            foreach (var waiting in _waiting.Values) waiting.LastDueTicks = 0;

            foreach (var (packet, priority) in packets)
            {
                var schedule = packet.Schedule;
                if (schedule.RuleState is { } rule && compiled.MatchByPid(schedule.ProcessId) != rule)
                {
                    schedule.ReservationBucket?.Refund(schedule.Bytes);
                    schedule = schedule with { DueTicks = now, ReservationBucket = null };
                }

                var waiting = _waiting[schedule.Flow];
                waiting.LastDueTicks = Math.Max(waiting.LastDueTicks, schedule.DueTicks);
                _delayedPackets.Enqueue(packet with { Schedule = schedule }, priority with { DueTicks = waiting.LastDueTicks });
            }
            Monitor.PulseAll(_delayGate);
        }
    }

    private void DelayedSendLoop()
    {
        try
        {
            DelayedPacket? sent = null;
            while (true)
            {
                DelayedPacket packet;
                lock (_delayGate)
                {
                    // Only once a packet has really been sent may the worker send past the queue again.
                    if (sent is { } done && --_waiting[done.Schedule.Flow].Count == 0)
                        _waiting.Remove(done.Schedule.Flow);
                    while (!TryDequeueDueDelayedPacket(out packet))
                    {
                        if (_delayerStopRequested && (!_delayerForceDrain || _delayedPackets.Count == 0))
                            return;

                        var wait = TimeUntilNextDelayedPacket();
                        if (wait == Timeout.InfiniteTimeSpan)
                            Monitor.Wait(_delayGate);
                        else
                            Monitor.Wait(_delayGate, wait);
                    }
                }

                SendDelayedPacket(packet);
                sent = packet;
            }
        }
        catch (Exception ex)
        {
            Fault(ex);
        }
    }

    private bool TryDequeueDueDelayedPacket(out DelayedPacket packet)
    {
        packet = default;
        if (_delayedPackets.Count == 0)
            return false;

        _delayedPackets.TryPeek(out _, out var priority);
        if (!_delayerForceDrain && priority.DueTicks > Stopwatch.GetTimestamp())
            return false;

        packet = _delayedPackets.Dequeue();
        _delayedPacketBytes -= packet.Packet.Length;
        return true;
    }

    private TimeSpan TimeUntilNextDelayedPacket()
    {
        if (_delayedPackets.Count == 0)
            return Timeout.InfiniteTimeSpan;

        _delayedPackets.TryPeek(out _, out var priority);
        long now = Stopwatch.GetTimestamp();
        if (priority.DueTicks <= now)
            return TimeSpan.Zero;

        double seconds = (priority.DueTicks - now) / (double)Stopwatch.Frequency;
        return TimeSpan.FromMilliseconds(Math.Clamp(Math.Ceiling(seconds * 1000), 1, 1000));
    }

    private void SendDelayedPacket(DelayedPacket packet)
    {
        var address = packet.Address;
        if (!_driver.Send(packet.Packet, packet.Packet.Length, ref address, out int err))
        {
            Log.Debug("Delayed WinDivertSend failed; err={Err} len={Len}", err, packet.Packet.Length);
        }
        else
        {
            RecordSuccessfulPacket(packet.Schedule);
        }
    }

    private void LogDelayBackpressure()
    {
        long now = Stopwatch.GetTimestamp();
        long last = Interlocked.Read(ref _lastDelayBackpressureLogTicks);
        if (last != 0 && Stopwatch.GetElapsedTime(last, now) < TimeSpan.FromSeconds(5))
            return;

        if (Interlocked.CompareExchange(ref _lastDelayBackpressureLogTicks, now, last) == last)
        {
            Log.Warning(
                "Delayed packet queue is full; dropping excess limited traffic so the configured cap remains enforced. queuedPackets={QueuedPackets} queuedBytes={QueuedBytes}",
                _delayedPackets.Count,
                _delayedPacketBytes);
        }
    }

    /// <summary>
    /// Look up the owning PID for the local endpoint of <paramref name="p"/>, find a matching rule, and
    /// reserve tokens. The schedule holds the stopwatch timestamp when the packet should be reinjected
    /// and the metadata recorded after a successful send. Returns false when the rule's backlog is full.
    /// The packet is then dropped rather than let past the limit: TCP retransmits and slows down, and
    /// UDP is policed.
    /// </summary>
    private bool TrySchedule(PacketHeaders.Parsed p, bool outbound, out PacketSchedule schedule)
    {
        var compiled = Volatile.Read(ref _compiled);
        int pid = FindOwner(p, outbound, hasRules: !compiled.IsEmpty);
        long dueTicks = Stopwatch.GetTimestamp();
        if (pid is <= 0 or 4)
        {
            schedule = PacketSchedule.Untracked(dueTicks);
            return true;
        }

        var rule = compiled.MatchByPid(pid);
        var bucket = outbound ? rule?.UploadBucket : rule?.DownloadBucket;
        if (bucket is not null)
        {
            if (!bucket.TryReserve(p.TotalLength, out dueTicks))
            {
                schedule = default;
                return false;
            }
            dueTicks = rule!.LimitDelay(dueTicks);
        }
        schedule = new PacketSchedule(dueTicks, pid, p.TotalLength, outbound, rule, bucket);
        return true;
    }

    /// <summary>
    /// Returns the PID that owns the packet's local endpoint, or 0 if none is listed. While rules are
    /// active, an unknown endpoint is looked up again at once, so a new connection is limited from its
    /// first packet instead of running free until the next periodic snapshot.
    /// </summary>
    private int FindOwner(PacketHeaders.Parsed p, bool outbound, bool hasRules)
    {
        // Local endpoint = src for outbound, dst for inbound.
        var endpoint = outbound
            ? new ConnectionTable.ConnectionKey(p.Protocol, p.SrcAddress, p.SrcPort)
            : new ConnectionTable.ConnectionKey(p.Protocol, p.DstAddress, p.DstPort);
        int pid = FindOwner(Volatile.Read(ref _connSnapshot), endpoint);
        if (pid > 0 || !hasRules) return pid;

        // Some traffic never has an owner. Rescan at most once per endpoint between periodic snapshots,
        // and spend no more than about a tenth of this thread's time on it.
        int sweep = Volatile.Read(ref _connSweep);
        if (sweep != _rescannedSweep)
        {
            _rescannedSweep = sweep;
            _rescannedEndpoints.Clear();
        }
        long started = Stopwatch.GetTimestamp();
        if (started < _nextRescanTicks || !_rescannedEndpoints.Add(endpoint)) return 0;

        pid = FindOwner(RefreshConnections(), endpoint);
        long finished = Stopwatch.GetTimestamp();
        _nextRescanTicks = finished + Math.Max(10 * (finished - started), Stopwatch.Frequency / 100);
        return pid;
    }

    private static int FindOwner(Dictionary<ConnectionTable.ConnectionKey, int> snapshot, ConnectionTable.ConnectionKey endpoint)
    {
        // Try exact match first, then the address-family wildcard listener entry.
        if (snapshot.TryGetValue(endpoint, out int pid)) return pid;
        var any = endpoint.LocalAddress.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
        return snapshot.GetValueOrDefault(endpoint with { LocalAddress = any });
    }

    private void RecordSuccessfulPacket(PacketSchedule schedule)
    {
        if (schedule.ProcessId <= 0 || schedule.Bytes <= 0)
            return;

        // Measure bytes that were actually reinjected, rather than bytes merely captured or
        // later discarded under backpressure. This keeps the UI aligned with effective traffic.
        var counters = _pidCounters.GetOrAdd(schedule.ProcessId, static _ => new ProcessCounters());
        if (schedule.Outbound)
        {
            Interlocked.Add(ref counters.UploadBytes, schedule.Bytes);
            if (schedule.RuleState is { } rule)
                Interlocked.Add(ref rule.UploadBytesSinceEmit, schedule.Bytes);
        }
        else
        {
            Interlocked.Add(ref counters.DownloadBytes, schedule.Bytes);
            if (schedule.RuleState is { } rule)
                Interlocked.Add(ref rule.DownloadBytesSinceEmit, schedule.Bytes);
        }
    }

    private void EmitThroughput(double seconds)
    {
        // The timer runs slightly long, so counting its bytes as one second would overstate every rate.
        long PerSecond(long bytes) => (long)Math.Round(bytes / Math.Max(seconds, 0.001));

        var ruleHandler = Throughput;
        if (ruleHandler is not null)
        {
            var compiled = Volatile.Read(ref _compiled);
            foreach (var (id, state) in compiled.AllStates())
            {
                long down = PerSecond(Interlocked.Exchange(ref state.DownloadBytesSinceEmit, 0));
                long up = PerSecond(Interlocked.Exchange(ref state.UploadBytesSinceEmit, 0));
                try { ruleHandler(this, new EngineThroughputEventArgs(id, down, up)); }
                catch (Exception ex) { Log.Warning(ex, "Throughput handler threw"); }
            }
        }

        var procHandler = ProcessThroughput;
        // Swap the counters dict atomically so the worker keeps tallying into a fresh one.
        var drained = Interlocked.Exchange(ref _pidCounters, new ConcurrentDictionary<int, ProcessCounters>());
        if (procHandler is not null)
        {
            var samples = new List<ProcessThroughputSample>(drained.Count);
            foreach (var (pid, c) in drained)
            {
                samples.Add(new ProcessThroughputSample(
                    pid,
                    PerSecond(Interlocked.Read(ref c.DownloadBytes)),
                    PerSecond(Interlocked.Read(ref c.UploadBytes))));
            }
            try { procHandler(this, new ProcessThroughputEventArgs(samples)); }
            catch (Exception ex) { Log.Warning(ex, "ProcessThroughput handler threw"); }
        }
    }
}

internal sealed class ProcessCounters
{
    public long DownloadBytes;
    public long UploadBytes;
}

internal enum DelayedEnqueueResult
{
    Enqueued,
    QueueFull,
    SendNow,
}

/// <summary>The unit that keeps its packet order: all traffic of one process in one direction.</summary>
internal readonly record struct PacketFlow(int ProcessId, bool Outbound);

internal sealed class WaitingPackets
{
    public int Count;
    public long LastDueTicks;
}

internal readonly record struct PacketSchedule(
    long DueTicks,
    int ProcessId,
    int Bytes,
    bool Outbound,
    RuleState? RuleState,
    TokenBucket? ReservationBucket)
{
    public PacketFlow Flow => new(ProcessId, Outbound);

    public static PacketSchedule Untracked(long dueTicks) => new(dueTicks, -1, 0, false, null, null);
}

internal readonly record struct DelayedPacket(
    byte[] Packet,
    WinDivertNative.Address Address,
    PacketSchedule Schedule);

internal readonly record struct DelayedPacketPriority(long DueTicks, long Sequence) : IComparable<DelayedPacketPriority>
{
    public int CompareTo(DelayedPacketPriority other)
    {
        int due = DueTicks.CompareTo(other.DueTicks);
        return due != 0 ? due : Sequence.CompareTo(other.Sequence);
    }
}

/// <summary>Compiled snapshot of the active rule set, with token buckets attached.</summary>
internal sealed class CompiledRules
{
    public static readonly CompiledRules Empty = new(Array.Empty<RuleState>());

    private readonly RuleState[] _states;

    private CompiledRules(RuleState[] states) { _states = states; }

    public bool IsEmpty => _states.Length == 0;

    /// <summary>
    /// Compiles the active rules. Rules that did not change keep their state from <paramref name="previous"/>,
    /// so editing one rule does not hand every other limited app a fresh burst.
    /// </summary>
    public static CompiledRules Build(IReadOnlyList<BandwidthRule> rules, CompiledRules? previous = null)
    {
        var list = new List<RuleState>(rules.Count);
        foreach (var r in rules)
        {
            if (!r.Enabled || r.IsExpired(DateTimeOffset.UtcNow)) continue;
            if (r.DownloadBytesPerSecond <= 0 && r.UploadBytesPerSecond <= 0) continue;
            list.Add(previous?._states.FirstOrDefault(s => s.Represents(r)) ?? new RuleState(r));
        }
        return new CompiledRules(list.ToArray());
    }

    public RuleState? MatchByPid(int pid)
    {
        if (pid <= 0 || pid == 4)
            return null;

        // Fast path: scan in declared order, first match wins.
        foreach (var s in _states)
        {
            if (s.Matches(pid)) return s;
        }
        return null;
    }

    public IEnumerable<KeyValuePair<Guid, RuleState>> AllStates()
    {
        foreach (var s in _states) yield return new KeyValuePair<Guid, RuleState>(s.RuleId, s);
    }
}

internal sealed class RuleState
{
    private const int MinimumBurstBytes = 1500;
    private const int MaximumBurstBytes = 256 * 1024;
    private const double BurstWindowSeconds = 0.05;

    // How much of a limited app's traffic may wait in one direction: one second at its cap. Without a
    // limit an app that offers more than its cap falls further and further behind. The minimum keeps
    // very low caps from dropping ordinary bursts, and the maximum leaves queue space for other rules.
    private const double BacklogSeconds = 1;
    private const int MinimumBacklogBytes = 128 * 1024;
    private const int MaximumBacklogBytes = 8 * 1024 * 1024;

    public Guid RuleId { get; }
    public TokenBucket? DownloadBucket { get; }
    public TokenBucket? UploadBucket { get; }

    public long DownloadBytesSinceEmit;
    public long UploadBytesSinceEmit;

    private readonly RuleMatchKind _kind;
    private readonly string _value;
    private readonly long _downloadBytesPerSecond;
    private readonly long _uploadBytesPerSecond;
    private readonly DateTimeOffset? _expiresAtUtc;
    private long _queuedDeadlineTicks;

    // Cached matched pids -> result, refreshed when needed.
    private readonly ConcurrentDictionary<int, PidMatchCacheEntry> _pidMatchCache = new();
    private static readonly TimeSpan PidMatchCacheTtl = TimeSpan.FromSeconds(10);

    public RuleState(BandwidthRule r)
    {
        RuleId = r.Id;
        _kind = r.MatchKind;
        _value = RuleMatchNormalizer.NormalizeForComparison(r.MatchKind, r.MatchValue);
        _expiresAtUtc = r.ExpiresAtUtc;
        _downloadBytesPerSecond = r.DownloadBytesPerSecond;
        _uploadBytesPerSecond = r.UploadBytesPerSecond;
        DownloadBucket = CreateBucket(r.DownloadBytesPerSecond);
        UploadBucket = CreateBucket(r.UploadBytesPerSecond);
    }

    private static TokenBucket? CreateBucket(long bytesPerSecond)
        => bytesPerSecond <= 0 ? null : new TokenBucket(
            bytesPerSecond,
            capacity: Math.Clamp(Math.Ceiling(bytesPerSecond * BurstWindowSeconds), MinimumBurstBytes, MaximumBurstBytes),
            maxBacklog: Math.Clamp(bytesPerSecond * BacklogSeconds, MinimumBacklogBytes, MaximumBacklogBytes));

    /// <summary>True if this state enforces exactly what <paramref name="r"/> asks for.</summary>
    public bool Represents(BandwidthRule r) =>
        RuleId == r.Id
        && _kind == r.MatchKind
        && _expiresAtUtc == r.ExpiresAtUtc
        && _downloadBytesPerSecond == r.DownloadBytesPerSecond
        && _uploadBytesPerSecond == r.UploadBytesPerSecond
        && string.Equals(_value, RuleMatchNormalizer.NormalizeForComparison(r.MatchKind, r.MatchValue), StringComparison.OrdinalIgnoreCase);

    public bool Matches(int pid)
    {
        if (_expiresAtUtc is { } end && DateTimeOffset.UtcNow >= end) return false;
        long now = Stopwatch.GetTimestamp();
        if (_pidMatchCache.TryGetValue(pid, out var cached)
            && Stopwatch.GetElapsedTime(cached.Timestamp, now) < PidMatchCacheTtl)
        {
            return cached.Matches;
        }

        bool result = false;
        try
        {
            switch (_kind)
            {
                case RuleMatchKind.ProcessId:
                    result = int.TryParse(_value, out var wantPid) && wantPid == pid;
                    break;

                case RuleMatchKind.ExecutableName:
                    result = string.Equals(GetProcessName(pid), _value, StringComparison.OrdinalIgnoreCase);
                    break;

                case RuleMatchKind.ExecutablePath:
                    result = MatchesPath(pid);
                    break;
            }
        }
        catch (ArgumentException)
        {
            result = false; // pid gone
        }
        catch
        {
            result = false;
        }

        if (_pidMatchCache.Count > 4096)
            _pidMatchCache.Clear();

        _pidMatchCache[pid] = new PidMatchCacheEntry(result, now);
        return result;
    }

    private static string GetProcessName(int pid)
    {
        if (ProcessImage.GetFileName(pid) is { } file)
            return RuleMatchNormalizer.NormalizeForComparison(RuleMatchKind.ExecutableName, file);
        using var p = Process.GetProcessById(pid);
        return p.ProcessName;
    }

    private bool MatchesPath(int pid)
    {
        if (string.Equals(ProcessImage.GetPath(pid), _value, StringComparison.OrdinalIgnoreCase)) return true;
        // A rule may hold the path the program was started with. That one differs, file name included, if it
        // was a link or if the program has renamed its own file since.
        using var p = Process.GetProcessById(pid);
        return string.Equals(p.MainModule?.FileName, _value, StringComparison.OrdinalIgnoreCase);
    }

    // Even packets already paced by this rule may only be held until its deadline.
    public long LimitDelay(long dueTicks)
    {
        if (_expiresAtUtc is not { } end) return dueTicks;
        long now = Stopwatch.GetTimestamp();
        var remaining = end - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) return now;
        if (dueTicks <= now || Stopwatch.GetElapsedTime(now, dueTicks) <= remaining) return dueTicks;
        // Use one queue priority for the deadline so the queue's sequence number preserves arrival order.
        // Reading the two clocks separately introduces jitter. Re-anchor only after a material clock adjustment.
        var deadline = now + (long)(remaining.TotalSeconds * Stopwatch.Frequency);
        if (_queuedDeadlineTicks == 0 || Math.Abs(deadline - _queuedDeadlineTicks) > Stopwatch.Frequency / 10)
            _queuedDeadlineTicks = deadline;
        return Math.Min(dueTicks, _queuedDeadlineTicks);
    }

    private readonly record struct PidMatchCacheEntry(bool Matches, long Timestamp);
}
