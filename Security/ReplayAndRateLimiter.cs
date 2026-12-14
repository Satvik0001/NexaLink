using System.Collections.Concurrent;
using NexaLink.SharedProtocol;

namespace NexaLink.Security;

/// <summary>
/// Prevents replay attacks (via bounded nonce cache & monotonic sequence numbers)
/// and enforces authentication & input rate limits.
/// </summary>
public sealed class ReplayAndRateLimiter
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _seenNonces = new();
    private readonly Queue<DateTimeOffset> _inputTimestamps = new();
    private readonly object _inputLock = new();
    private readonly object _authLock = new();
    private readonly TimeProvider _timeProvider;

    private int _consecutiveAuthFailures;
    private DateTimeOffset _lockoutUntilUtc = DateTimeOffset.MinValue;
    private long _lastControlSequence = -1;

    public ReplayAndRateLimiter(TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool TryRegisterNonce(string nonceBase64, TimeSpan maxAge)
    {
        if (string.IsNullOrWhiteSpace(nonceBase64) || nonceBase64.Length > 128)
            return false;

        var now = _timeProvider.GetUtcNow();

        // Prune expired nonces occasionally to bound memory
        if (_seenNonces.Count > 2048)
        {
            foreach (var kv in _seenNonces)
            {
                if (kv.Value < now)
                    _seenNonces.TryRemove(kv.Key, out _);
            }
        }

        return _seenNonces.TryAdd(nonceBase64, now.Add(maxAge));
    }

    public bool ValidateMonotonicSequence(long sequence)
    {
        if (sequence <= _lastControlSequence)
            return false;
        _lastControlSequence = sequence;
        return true;
    }

    public void ResetSequence()
    {
        _lastControlSequence = -1;
    }

    public bool IsAuthLockedOut(out TimeSpan remaining)
    {
        lock (_authLock)
        {
            var now = _timeProvider.GetUtcNow();
            if (now < _lockoutUntilUtc)
            {
                remaining = _lockoutUntilUtc - now;
                return true;
            }
            remaining = TimeSpan.Zero;
            return false;
        }
    }

    public void RecordAuthFailure()
    {
        lock (_authLock)
        {
            _consecutiveAuthFailures++;
            if (_consecutiveAuthFailures >= ProtocolConstants.MaxAuthFailuresBeforeLockout)
            {
                _lockoutUntilUtc = _timeProvider.GetUtcNow().AddSeconds(ProtocolConstants.AuthLockoutSeconds);
                _consecutiveAuthFailures = 0;
            }
        }
    }

    public void RecordAuthSuccess()
    {
        lock (_authLock)
        {
            _consecutiveAuthFailures = 0;
            _lockoutUntilUtc = DateTimeOffset.MinValue;
        }
    }

    public bool AllowInputEvent()
    {
        lock (_inputLock)
        {
            var now = _timeProvider.GetUtcNow();
            var windowStart = now.AddSeconds(-1);
            while (_inputTimestamps.Count > 0 && _inputTimestamps.Peek() < windowStart)
            {
                _inputTimestamps.Dequeue();
            }

            if (_inputTimestamps.Count >= ProtocolConstants.MaxInputsPerSecond)
                return false;

            _inputTimestamps.Enqueue(now);
            return true;
        }
    }
}
