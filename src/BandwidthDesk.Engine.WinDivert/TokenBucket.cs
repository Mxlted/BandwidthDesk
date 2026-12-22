using System;
using System.Diagnostics;

namespace BandwidthDesk.Engine.WinDivert;

/// <summary>
/// Simple thread-safe token bucket measured in bytes.
/// Capacity == burst allowed above the steady rate.
/// Backlog == bytes that may be waiting for their turn before further packets are refused.
/// </summary>
internal sealed class TokenBucket
{
    private readonly object _gate = new();
    private double _tokens;
    private double _ratePerSecond;
    private double _capacity;
    private readonly double _maxBacklog;
    private long _lastTicks;

    public TokenBucket(double ratePerSecond, double capacity, double maxBacklog)
    {
        _ratePerSecond = ratePerSecond;
        _capacity = capacity;
        _maxBacklog = maxBacklog;
        _tokens = capacity;
        _lastTicks = Stopwatch.GetTimestamp();
    }

    public double RatePerSecond
    {
        get { lock (_gate) return _ratePerSecond; }
    }

    public void Reconfigure(double ratePerSecond, double capacity)
    {
        lock (_gate)
        {
            _ratePerSecond = ratePerSecond;
            _capacity = capacity;
            if (_tokens > capacity) _tokens = capacity;
            _lastTicks = Stopwatch.GetTimestamp();
        }
    }

    /// <summary>
    /// Reserves tokens for <paramref name="bytes"/> and gives the stopwatch timestamp when the packet
    /// should be sent. The bucket goes negative to model packets already waiting. Returns false without
    /// reserving anything once the allowed backlog is waiting.
    /// </summary>
    public bool TryReserve(int bytes, out long dueTicks)
    {
        lock (_gate)
        {
            Refill();
            long now = Stopwatch.GetTimestamp();
            dueTicks = now;
            if (_tokens <= -_maxBacklog)
                return false;

            double needed = bytes - _tokens;
            _tokens -= bytes;
            if (needed > 0)
            {
                double seconds = needed / Math.Max(_ratePerSecond, 1);
                dueTicks = now + Math.Max((long)Math.Ceiling(seconds * Stopwatch.Frequency), 1);
            }
            return true;
        }
    }

    /// <summary>
    /// Cancels a reservation when a packet is intentionally dropped before reinjection.
    /// This prevents a dropped packet from leaving pacing debt behind for later traffic.
    /// </summary>
    public void Refund(int bytes)
    {
        lock (_gate)
        {
            Refill();
            _tokens = Math.Min(_capacity, _tokens + bytes);
        }
    }

    /// <summary>
    /// Consume without throttling (used when no rate limit applies); still drains for telemetry.
    /// </summary>
    public void ForceConsume(int bytes)
    {
        lock (_gate)
        {
            Refill();
            _tokens -= bytes;
            if (_tokens < -_capacity) _tokens = -_capacity;
        }
    }

    private void Refill()
    {
        long now = Stopwatch.GetTimestamp();
        double elapsed = (now - _lastTicks) / (double)Stopwatch.Frequency;
        if (elapsed <= 0) return;
        _lastTicks = now;
        _tokens = Math.Min(_capacity, _tokens + elapsed * _ratePerSecond);
    }
}
