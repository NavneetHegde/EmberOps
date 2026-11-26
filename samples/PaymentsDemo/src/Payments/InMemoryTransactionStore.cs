using System.Globalization;

namespace Payments;

/// <summary>Thread-safe in-memory transaction store.</summary>
public sealed class InMemoryTransactionStore
{
    private readonly List<Transaction> _transactions = [];
    private readonly Lock _gate = new();
    private int _lastId;

    public InMemoryTransactionStore(int firstId = 7781)
    {
        _lastId = firstId - 1;
    }

    /// <summary>A snapshot of all transactions.</summary>
    public IReadOnlyList<Transaction> All
    {
        get
        {
            lock (_gate)
            {
                return [.. _transactions];
            }
        }
    }

    public string NextId() => Interlocked.Increment(ref _lastId).ToString(CultureInfo.InvariantCulture);

    public Transaction Add(Transaction transaction)
    {
        lock (_gate)
        {
            _transactions.Add(transaction);
        }

        return transaction;
    }
}
