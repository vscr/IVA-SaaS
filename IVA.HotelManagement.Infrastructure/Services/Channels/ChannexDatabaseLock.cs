using Microsoft.EntityFrameworkCore;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;

namespace IVA.HotelManagement.Infrastructure.Services.Channels;

/// <summary>Coordinates the worker, admin actions and multiple instances using the same PostgreSQL
/// database via a session-owned advisory lock (<c>pg_try_advisory_lock</c>).</summary>
public sealed class ChannexDatabaseLock(ApplicationDbContext db, Guid? targetTenantId = null) : IAsyncDisposable
{
    private bool held;
    private long key;

    private string Resource
    {
        get
        {
            var current = db.CurrentTenantId;
            if (targetTenantId is { } explicitId && current != Guid.Empty && current != explicitId)
                throw new InvalidOperationException("Channex kilidi farklı tenant için alınamaz.");
            var tenantId = targetTenantId ?? current;
            if (tenantId == Guid.Empty)
                throw new InvalidOperationException("Tenant bağlamı olmadan Channex kilidi alınamaz.");
            return tenantId == Tenancy.SingleTenantCompatibility.TenantId
                ? "IVA.Channex.Staging" : $"IVA.Channex.Staging:{tenantId:N}";
        }
    }

    public async Task AcquireAsync(CancellationToken ct)
    {
        key = AdvisoryLockKey.From(Resource);
        await db.Database.OpenConnectionAsync(ct);
        using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT pg_try_advisory_lock(@key);";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@key";
        parameter.Value = key;
        command.Parameters.Add(parameter);
        var acquired = (bool)(await command.ExecuteScalarAsync(ct))!;
        if (!acquired)
        {
            await db.Database.CloseConnectionAsync();
            throw new ChannexStagingException("Başka bir Channex işlemi çalışıyor. Kısa süre sonra tekrar deneyin.",
                code: ChannexStagingException.LockBusyCode);
        }
        held = true;
    }

    public async ValueTask DisposeAsync()
    {
        if (!held) return;
        try
        {
            using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT pg_advisory_unlock(@key);";
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@key";
            parameter.Value = key;
            command.Parameters.Add(parameter);
            await command.ExecuteNonQueryAsync();
        }
        finally { await db.Database.CloseConnectionAsync(); held = false; }
    }
}
