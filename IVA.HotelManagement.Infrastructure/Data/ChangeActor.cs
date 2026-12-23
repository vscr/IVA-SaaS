namespace IVA.HotelManagement.Infrastructure.Data;

/// <summary>
/// 05.10.2026 (Faz 6.3): değişiklik geçmişinde "kim". Web isteğinde ara katman kullanıcı adını (oturumsuz: "Misafir")
/// koyar; arka plan işleri <c>using (ChangeActor.Begin("Channex"))</c> ile kendi adını verir. Hiçbiri yoksa "Sistem".
/// Değer async akışla taşınır (AsyncLocal); Begin'i çağıran metodun beklediği her işe geçer.
/// </summary>
public static class ChangeActor
{
    public const string Guest = "Misafir";
    public const string System = "Sistem";

    private static readonly AsyncLocal<string?> CurrentValue = new();

    public static string Current => string.IsNullOrWhiteSpace(CurrentValue.Value) ? System : CurrentValue.Value!;

    public static IDisposable Begin(string? actor)
    {
        var previous = CurrentValue.Value;
        CurrentValue.Value = actor?.Trim();
        return new Scope(previous);
    }

    private sealed class Scope(string? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            CurrentValue.Value = previous;
        }
    }
}
