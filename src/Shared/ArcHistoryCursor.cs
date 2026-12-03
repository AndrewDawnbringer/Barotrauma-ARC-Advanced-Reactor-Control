using System;
using System.Collections.Generic;

namespace ARC;

/// <summary>
/// Tracks which Terminal history lines have already been seen so the
/// command poller stays correct when the Terminal trims messageHistory
/// from the front at its cap (vanilla 60, 150 on ARC terminals when the
/// cap patch is active). The cursor does not depend on the number: a raw
/// index equal to Count is not enough, because at the cap a new command
/// keeps Count unchanged and would be skipped.
/// </summary>
internal sealed class ArcHistoryCursor
{
    private readonly List<string> _snapshot = new();

    internal int SnapshotCount => _snapshot.Count;

    /// <summary>
    /// Index of the first line in <paramref name="current"/> that was not
    /// in the previous snapshot. Lines before this index are already seen
    /// (possibly after a front-trim).
    /// </summary>
    internal int FindNewStart(IReadOnlyList<string> current)
    {
        int removed = CountRemoved(_snapshot, current);
        int start = _snapshot.Count - removed;
        if (start < 0)
        {
            start = 0;
        }

        if (start > current.Count)
        {
            start = current.Count;
        }

        return start;
    }

    internal void Sync(IReadOnlyList<string> current)
    {
        _snapshot.Clear();
        for (int i = 0; i < current.Count; i++)
        {
            _snapshot.Add(current[i]);
        }
    }

    /// <summary>
    /// How many lines were dropped from the front of <paramref name="previous"/>
    /// to align it with <paramref name="current"/>.
    /// </summary>
    internal static int CountRemoved(IReadOnlyList<string> previous, IReadOnlyList<string> current)
    {
        for (int removed = 0; removed <= previous.Count; removed++)
        {
            int keep = previous.Count - removed;
            if (keep > current.Count)
            {
                continue;
            }

            bool match = true;
            for (int i = 0; i < keep; i++)
            {
                if (!string.Equals(previous[removed + i], current[i], StringComparison.Ordinal))
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return removed;
            }
        }

        return previous.Count;
    }
}