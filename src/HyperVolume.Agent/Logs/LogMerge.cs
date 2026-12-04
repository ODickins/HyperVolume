namespace HyperVolume.Agent.Logs;

/// <summary>
/// Interleaves streams that are each already in order (a kind's files, or one poll's new entries per file) by instant,
/// as a k-way merge: one item per stream held, a priority queue on its instant, so memory doesn't grow with the total
/// size. Ties: kind name (ordinal), then stream order. A stream is never reordered (a clock stepping back within a
/// file mustn't shuffle it), and an item that <c>followsPrevious</c> comes straight after the item before it in its
/// stream.
/// </summary>
public static class LogMerge
{
    /// <summary>Merges <paramref name="streams"/> (listed in kind, then file order).</summary>
    public static IEnumerable<T> Merge<T>(IReadOnlyList<IEnumerable<T>> streams, Func<T, long> instant, Func<T, string> kind, Func<T, bool> followsPrevious)
    {
        ArgumentNullException.ThrowIfNull(streams);
        ArgumentNullException.ThrowIfNull(instant);
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(followsPrevious);
        var enumerators = new List<IEnumerator<T>>(streams.Count);
        try
        {
            var queue = new PriorityQueue<int, (long Instant, string Kind, int Stream)>(KeyComparer.Instance);
            for (var i = 0; i < streams.Count; i++)
            {
                var enumerator = streams[i].GetEnumerator();
                enumerators.Add(enumerator);
                if (enumerator.MoveNext())
                {
                    queue.Enqueue(i, (instant(enumerator.Current), kind(enumerator.Current), i));
                }
            }

            while (queue.TryDequeue(out var index, out _))
            {
                var enumerator = enumerators[index];
                yield return enumerator.Current;
                var more = enumerator.MoveNext();
                while (more && followsPrevious(enumerator.Current))
                {
                    yield return enumerator.Current;
                    more = enumerator.MoveNext();
                }

                if (more)
                {
                    queue.Enqueue(index, (instant(enumerator.Current), kind(enumerator.Current), index));
                }
            }
        }
        finally
        {
            foreach (var enumerator in enumerators)
            {
                enumerator.Dispose();
            }
        }
    }

    /// <summary>Merges log entries (<see cref="LogEntry.SortTicks"/>, the file's kind, <see cref="LogEntry.FollowsPrevious"/>).</summary>
    public static IEnumerable<LogEntry> Entries(IReadOnlyList<IEnumerable<LogEntry>> streams) =>
        Merge(streams, e => e.SortTicks, e => e.File.Kind, e => e.FollowsPrevious);

    private sealed class KeyComparer : IComparer<(long Instant, string Kind, int Stream)>
    {
        public static readonly KeyComparer Instance = new();

        public int Compare((long Instant, string Kind, int Stream) x, (long Instant, string Kind, int Stream) y)
        {
            var instant = x.Instant.CompareTo(y.Instant);
            if (instant != 0)
            {
                return instant;
            }

            var kind = string.CompareOrdinal(x.Kind, y.Kind);
            return kind != 0 ? kind : x.Stream.CompareTo(y.Stream);
        }
    }
}
