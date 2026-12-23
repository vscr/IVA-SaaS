using Microsoft.EntityFrameworkCore;
using IVA.HotelManagement.Infrastructure.Data;

namespace IVA.HotelManagement.Infrastructure.Services.Tenancy;

/// <summary>
/// Görev başına, tenant başına karşılıklı dışlama. Aynı PostgreSQL veritabanını paylaşan birden
/// çok uygulama örneği/döngü, aynı (görev, otel) çiftini eşzamanlı çalıştıramaz. Kilit,
/// session-sahipli <c>pg_try_advisory_lock</c>'tur (bağlantı açık tutulur, dispose'da
/// <c>pg_advisory_unlock</c> ile serbest bırakılır). Çekişmede fırlatmaz; <c>TryAcquireAsync</c>
/// false döner, böylece çağıran bu turu atlar.
/// </summary>
public sealed class TenantJobLock(ApplicationDbContext db) : IAsyncDisposable
{
    private bool _held;
    private long _key;

    public async Task<bool> TryAcquireAsync(string jobName, CancellationToken ct)
    {
        if (_held) throw new InvalidOperationException("Görev kilidi zaten alınmış.");
        var tenantId = db.CurrentTenantId;
        if (tenantId == Guid.Empty)
            throw new InvalidOperationException("Tenant bağlamı olmadan görev kilidi alınamaz.");

        _key = AdvisoryLockKey.From($"IVA.Job:{jobName}:{tenantId:N}");
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT pg_try_advisory_lock(@key);";
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@key";
            parameter.Value = _key;
            command.Parameters.Add(parameter);

            // pg_try_advisory_lock: true = alındı, false = başka örnek tutuyor.
            var acquired = (bool)(await command.ExecuteScalarAsync(ct))!;
            if (!acquired)
            {
                await db.Database.CloseConnectionAsync();
                return false;
            }
            _held = true;
            return true;
        }
        catch
        {
            await db.Database.CloseConnectionAsync();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_held) return;
        try
        {
            using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT pg_advisory_unlock(@key);";
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@key";
            parameter.Value = _key;
            command.Parameters.Add(parameter);
            await command.ExecuteNonQueryAsync();
        }
        catch { /* bağlantı kapanmış olabilir; serbest bırakma en iyi çabadır. */ }
        finally
        {
            await db.Database.CloseConnectionAsync();
            _held = false;
        }
    }
}
