namespace Cicada;

public sealed class InterviewAudio
{
    const int Capacity = Segmenter.Rate * 18;
    readonly short[] ring = new short[Capacity];
    readonly object gate = new();
    bool enabled;
    int next, count;

    public void SetEnabled(bool value)
    {
        lock (gate)
        {
            enabled = value;
            next = count = 0;
            Array.Clear(ring);
        }
    }

    public void Add(ReadOnlySpan<short> pcm)
    {
        lock (gate)
        {
            if (!enabled) return;
            pcm = pcm[Math.Max(0, pcm.Length - Capacity)..];
            var first = Math.Min(pcm.Length, Capacity - next);
            pcm[..first].CopyTo(ring.AsSpan(next));
            pcm[first..].CopyTo(ring);
            next = (next + pcm.Length) % Capacity;
            count = Math.Min(count + pcm.Length, Capacity);
        }
    }

    public short[] Snapshot()
    {
        lock (gate)
        {
            var copy = new short[count];
            var start = (next - count + Capacity) % Capacity;
            var first = Math.Min(count, Capacity - start);
            ring.AsSpan(start, first).CopyTo(copy);
            ring.AsSpan(0, count - first).CopyTo(copy.AsSpan(first));
            return copy;
        }
    }
}
