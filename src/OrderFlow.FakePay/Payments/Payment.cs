namespace OrderFlow.FakePay.Payments;

public enum PaymentStatus
{
    Pending,
    Succeeded,
    Failed,
    Refunded,
}

/// <summary>A payment held in memory. FakePay is a simulator: payments are lost when it restarts.</summary>
public sealed record Payment(
    string Id, string Reference, decimal Amount, string Currency, PaymentStatus Status, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt);

public enum ChangeOutcome
{
    Changed,
    Unchanged,
    NotFound,
    WrongStatus,
    Expired,
}

/// <summary>
/// Thread-safe in-memory payment store. One payment per merchant reference, so a merchant that
/// retries "create payment" for the same order gets the same payment back.
/// </summary>
public sealed class PaymentStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Payment> _byId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _idByReference = new(StringComparer.Ordinal);

    /// <summary>Returns the payment for <paramref name="candidate"/>'s reference, adding the candidate if there is none.</summary>
    public (Payment Payment, bool Created) GetOrAdd(Payment candidate)
    {
        lock (_gate)
        {
            if (_idByReference.TryGetValue(candidate.Reference, out var existingId))
            {
                return (_byId[existingId], false);
            }

            _byId[candidate.Id] = candidate;
            _idByReference[candidate.Reference] = candidate.Id;
            return (candidate, true);
        }
    }

    public Payment? Find(string id)
    {
        lock (_gate)
        {
            return _byId.GetValueOrDefault(id);
        }
    }

    /// <summary>The customer pays (or fails to pay) on the hosted page.</summary>
    public (ChangeOutcome Outcome, Payment? Payment) Complete(string id, bool succeeded, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_byId.TryGetValue(id, out var payment))
            {
                return (ChangeOutcome.NotFound, null);
            }

            if (payment.Status != PaymentStatus.Pending)
            {
                return (ChangeOutcome.WrongStatus, payment);
            }

            if (now >= payment.ExpiresAt)
            {
                return (ChangeOutcome.Expired, payment);
            }

            var updated = payment with { Status = succeeded ? PaymentStatus.Succeeded : PaymentStatus.Failed };
            _byId[id] = updated;
            return (ChangeOutcome.Changed, updated);
        }
    }

    /// <summary>Refunds a succeeded payment. Refunding twice is harmless and reports <see cref="ChangeOutcome.Unchanged"/>.</summary>
    public (ChangeOutcome Outcome, Payment? Payment) Refund(string id)
    {
        lock (_gate)
        {
            if (!_byId.TryGetValue(id, out var payment))
            {
                return (ChangeOutcome.NotFound, null);
            }

            if (payment.Status == PaymentStatus.Refunded)
            {
                return (ChangeOutcome.Unchanged, payment);
            }

            if (payment.Status != PaymentStatus.Succeeded)
            {
                return (ChangeOutcome.WrongStatus, payment);
            }

            var updated = payment with { Status = PaymentStatus.Refunded };
            _byId[id] = updated;
            return (ChangeOutcome.Changed, updated);
        }
    }
}
