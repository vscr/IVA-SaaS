namespace IVA.HotelManagement.Core.Helpers;

/// <summary>
/// Kartla kapora (ön ödeme) tutarı (Heritage PrepaymentDeposit, 09.10.2026 satış 5b). Tutar, rezervasyon anında iptal/ön
/// ödeme koşulundan dondurulan <c>Reservation.PrepaymentAmount</c>'tır (İptal ve Ön Ödeme → "ön ödeme (gece)"); misafire
/// koşul metninde söylenen tutarla aynıdır, sonradan değişen fiyat ya da ayar kaporayı değiştirmez. Onay sayfasındaki
/// "Ön ödeme ile kesinleştir" düğmesi ve ödeme başlatma yalnız bu hesabı kullanır.
/// </summary>
public static class PrepaymentDeposit
{
    public const decimal MinAmount = 1m;

    public readonly record struct Row(bool IsPending, decimal PaidAmount, decimal TotalPrice, decimal PrepaymentAmount);

    /// <summary>
    /// Kapora bağlantısının tutarı: tüm odalar beklemedeyken dondurulan ön ödemenin henüz ödenmemiş kısmı (hiç ödeme
    /// yoksa ön ödemenin tamamı). Ön ödeme yoksa (0 gece), ₺1'in altında kaldıysa ya da kalanın tamamına eşit/büyükse 0 —
    /// o durumda yalnız tam ödeme sunulur.
    /// </summary>
    public static decimal For(IReadOnlyCollection<Row> rows)
    {
        var deposit = Shortfall(rows);
        var remaining = rows.Sum(r => Math.Max(0, r.TotalPrice - r.PaidAmount));
        return deposit < MinAmount || deposit >= remaining ? 0 : deposit;
    }

    /// <summary>
    /// Ön ödeme açığı (ürün kararı 04.11.2026, online ödeme testi B4): tüm odalar beklemedeyken dondurulan ön ödemeden
    /// (konaklama tutarıyla sınırlı) ödenenler düşülür. ₺1'in altındaki fark kur/kuruş yuvarlaması sayılır ve 0 döner.
    /// Ön ödeme ayarı 0 olan otelde ya da beklemede olmayan odada her zaman 0.
    /// </summary>
    public static decimal Shortfall(IReadOnlyCollection<Row> rows)
    {
        if (rows.Count == 0 || rows.Any(r => !r.IsPending)) return 0;
        var required = rows.Sum(r => Math.Min(Math.Max(0, r.PrepaymentAmount), Math.Max(0, r.TotalPrice)));
        var gap = required - rows.Sum(r => Math.Max(0, r.PaidAmount));
        return gap < MinAmount ? 0 : gap;
    }

    /// <summary>Online tahsilattan sonra beklemedeki odalar otomatik onaylanır mı: ön ödeme karşılandıysa evet.</summary>
    public static bool Covered(IReadOnlyCollection<Row> rows) => Shortfall(rows) == 0;
}

/// <summary>
/// Online tahsilatın grup odalarına paylaştırılması (Heritage: kalanlarla orantılı, kuruş farkı son odaya). Hiçbir oda
/// kalanını aşmaz; tutar toplam kalanı aşmıyorsa payların toplamı daima tutara eşittir (yuvarlama artığı boşta kalmaz).
/// </summary>
public static class PaymentAllocation
{
    public static decimal[] Split(decimal amount, IReadOnlyList<decimal> remainings)
    {
        var caps = remainings.Select(r => Math.Max(0, r)).ToArray();
        var shares = new decimal[caps.Length];
        var total = caps.Sum();
        if (total <= 0 || amount <= 0) return shares;
        var toApply = Math.Min(amount, total);
        var unapplied = toApply;
        var last = Array.FindLastIndex(caps, c => c > 0);
        for (var i = 0; i < caps.Length; i++)
        {
            if (caps[i] == 0) continue;
            shares[i] = i == last
                ? Math.Min(caps[i], unapplied)
                : Math.Min(caps[i], Math.Round(toApply * caps[i] / total, 2));
            unapplied -= shares[i];
        }
        // Önceki payların aşağı yuvarlanmasından kalan kuruşlar boşluğu olan odalara.
        for (var i = 0; i < caps.Length && unapplied > 0; i++)
        {
            var add = Math.Min(caps[i] - shares[i], unapplied);
            shares[i] += add;
            unapplied -= add;
        }
        return shares;
    }
}
