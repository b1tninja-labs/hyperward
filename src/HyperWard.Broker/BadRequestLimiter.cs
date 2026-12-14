namespace HyperWard.Broker;

/// <summary>
/// A token bucket per caller for the requests that write an audit record about nothing a caller was granted: an unknown op, a
/// line that does not parse. Without it, a caller that is allowed to connect could write records as fast as it can send lines and
/// push every earlier record out of the kept files. A caller gets <c>perMinute</c> such records in a burst and then that many
/// more each minute; the rest get an error reply and no record, and one summary record says how many were skipped.
/// </summary>
internal sealed class BadRequestLimiter(int perMinute, TimeProvider? time = null)
{
    /// <summary>The default: generous for a client with a bug, hopeless for a flood.</summary>
    public const int DefaultPerMinute = 60;

    private const int MaxCallers = 4096;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly double _capacity = Math.Max(1, perMinute);
    private readonly object _gate = new();
    private readonly Dictionary<string, Bucket> _buckets = [];

    private sealed class Bucket(double tokens, long stamp)
    {
        public double Tokens = tokens;
        public long Stamp = stamp;
        public int Skipped;
    }

    /// <summary>
    /// Takes a token for <paramref name="caller"/>. Returns false, and counts the request as skipped, when none is left;
    /// <paramref name="skippedBefore"/> then counts the requests skipped in this run (1 for the first, which is the moment to say so once); when a token is granted it says how many were skipped since the last one.
    /// </summary>
    public bool TryTake(string caller, out int skippedBefore)
    {
        lock (_gate)
        {
            var now = _time.GetTimestamp();
            if (!_buckets.TryGetValue(caller, out var b))
            {
                if (_buckets.Count >= MaxCallers)
                {
                    _buckets.Clear();
                }

                b = _buckets[caller] = new Bucket(_capacity, now);
            }

            b.Tokens = Math.Min(_capacity, b.Tokens + _time.GetElapsedTime(b.Stamp, now).TotalMinutes * _capacity);
            b.Stamp = now;
            if (b.Tokens < 1)
            {
                skippedBefore = ++b.Skipped;
                return false;
            }

            b.Tokens -= 1;
            skippedBefore = b.Skipped;
            b.Skipped = 0;
            return true;
        }
    }
}
