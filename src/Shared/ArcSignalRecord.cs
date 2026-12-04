using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace ARC;

/// <summary>
/// SPEC 4.4: when each source last sent a signal into each input pin of the
/// terminal (game clock, seconds). Vanilla keeps only the last signal of a
/// connection (Connection.LastReceivedSignal), so with two reactors on one
/// shared input only the reactor that sent last in the frame could be seen.
/// This keeps one time per (pin, source), so every reactor on a shared input
/// counts. Pure (no game types) so the offline tests can run it.
/// </summary>
internal sealed class ArcSignalRecord
{
    private readonly Dictionary<(string Pin, object Source), double> _last = new(new KeyComparer());

    internal int Count => _last.Count;

    internal void Record(string pin, object? source, double now)
    {
        if (string.IsNullOrEmpty(pin) || source == null)
        {
            return;
        }

        _last[(pin, source)] = now;
    }

    internal bool IsFresh(string pin, object source, double now, double maxAgeSeconds)
    {
        return _last.TryGetValue((pin, source), out double time) && now - time <= maxAgeSeconds;
    }

    /// <summary>Drops removed sources and entries older than <paramref name="maxAgeSeconds"/>.</summary>
    internal int Prune(Func<object, bool> isGone, double now, double maxAgeSeconds)
    {
        var drop = new List<(string, object)>();
        foreach (var pair in _last)
        {
            if (isGone(pair.Key.Source) || now - pair.Value > maxAgeSeconds)
            {
                drop.Add(pair.Key);
            }
        }

        foreach (var key in drop)
        {
            _last.Remove(key);
        }

        return drop.Count;
    }

    internal void Clear() => _last.Clear();

    private sealed class KeyComparer : IEqualityComparer<(string Pin, object Source)>
    {
        public bool Equals((string Pin, object Source) a, (string Pin, object Source) b)
        {
            return string.Equals(a.Pin, b.Pin, StringComparison.Ordinal) && ReferenceEquals(a.Source, b.Source);
        }

        public int GetHashCode((string Pin, object Source) key)
        {
            return HashCode.Combine(StringComparer.Ordinal.GetHashCode(key.Pin), RuntimeHelpers.GetHashCode(key.Source));
        }
    }
}
