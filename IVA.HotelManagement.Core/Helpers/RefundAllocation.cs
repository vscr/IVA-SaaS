namespace IVA.HotelManagement.Core.Helpers;

/// <summary>Exact cent allocation against the remaining balances of one card payment.</summary>
public static class RefundAllocation
{
    public static Dictionary<int, decimal> Split(decimal amount, IReadOnlyDictionary<int, decimal> balances)
    {
        var rows = balances.Where(x => x.Value > 0).OrderBy(x => x.Key).ToList();
        var total = rows.Sum(x => x.Value);
        if (amount < 0 || decimal.Round(amount, 2) != amount || amount > total)
            throw new ArgumentOutOfRangeException(nameof(amount));
        if (amount == 0) return [];
        var shares = rows.ToDictionary(x => x.Key, x => decimal.Floor(x.Value / total * amount * 100) / 100);
        var remainder = amount - shares.Values.Sum();
        foreach (var row in rows.OrderByDescending(x => x.Value / total * amount - shares[x.Key]).ThenBy(x => x.Key))
        {
            if (remainder == 0) break;
            if (shares[row.Key] + .01m > row.Value) continue;
            shares[row.Key] += .01m; remainder -= .01m;
        }
        if (remainder != 0) throw new InvalidOperationException("İade kuruşları dağıtılamadı.");
        return shares;
    }

    /// <summary>Never offer a currency amount whose TRY impact can exceed the room budget.</summary>
    public static decimal InPaymentCurrency(decimal budgetTry, decimal rate) =>
        rate <= 0 ? 0 : Math.Max(0, decimal.Floor(budgetTry / rate * 100) / 100);
}
