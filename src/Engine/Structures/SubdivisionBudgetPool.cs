using System.Threading;

namespace Engine.Structures;

/// <summary>
/// A finite subdivision reserve shared by multiple adaptive blocks, for example all blocks in one ship.
/// Every successful tree split consumes one unit. The pool is thread-safe and never replenishes automatically:
/// allocated subdivision nodes remain part of the structure's memory footprint even if their material is destroyed.
/// </summary>
public sealed class SubdivisionBudgetPool
{
    private int _remaining;

    public SubdivisionBudgetPool(int capacity)
    {
        if (capacity < 0)
            throw new ArgumentOutOfRangeException(nameof(capacity));

        Capacity = capacity;
        _remaining = capacity;
    }

    public int Capacity { get; }
    public int Remaining => Volatile.Read(ref _remaining);
    public int Consumed => Capacity - Remaining;

    /// <summary>Atomically reserves subdivision capacity for one split or a batch of splits.</summary>
    public bool TryConsume(int amount = 1)
    {
        if (amount <= 0)
            throw new ArgumentOutOfRangeException(nameof(amount));

        while (true)
        {
            int current = Volatile.Read(ref _remaining);
            if (current < amount)
                return false;

            if (Interlocked.CompareExchange(ref _remaining, current - amount, current) == current)
                return true;
        }
    }
}
