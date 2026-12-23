using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Web.Services;

public enum ChannelSource { Off, Ical, Channex }

public sealed record ChannelSourceOverview(ChannelSource Current, bool IcalAvailable, bool ChannexAvailable,
    ChannexActivationStatus Channex, int OpenIcalRecords, int OpenChannexRecords)
{
    // Records another source wrote stay as they are; the hotel is told about them before it moves on.
    public int RecordsLeftBehind(ChannelSource target) => target switch
    {
        ChannelSource.Ical => OpenChannexRecords,
        ChannelSource.Channex => OpenIcalRecords,
        _ => OpenIcalRecords + OpenChannexRecords
    };
}

// Detail: support-facing technical text (raw Channex error); never shown in the hotel panel, only logged
// (the platform's hotel detail shows the stored Channex error itself).
public sealed record ChannelSourceChange(bool Changed, bool NeedsConfirmation, int RecordsLeftBehind, string? Message, string? Error,
    string? Detail = null);

/// <summary>
/// The hotel's single choice of where OTA records come from: iCal, Channex or neither. Channex is turned on before
/// iCal is turned off, and off before iCal is turned on, so the two never write together; a failed Channex setup
/// leaves iCal running. Moving between sources never touches existing records: they stay for the hotel to manage,
/// and the same booking arriving from the new source opens the usual conflict warning.
/// </summary>
public sealed class ChannelSourceService(ApplicationDbContext db, IModuleService modules, ISiteSettingService settings,
    ChannexActivationService channex)
{
    public async Task<ChannelSourceOverview> GetAsync(CancellationToken ct = default)
    {
        var status = await channex.GetStatusAsync(db.CurrentTenantId, ct);
        var ical = await modules.IsEnabledAsync(ModuleKeys.IcalSync);
        var icalOn = ical && await settings.GetValueAsync(ChannelSourceGuard.IcalSettingKey) == "true";
        var today = DateTime.UtcNow.Date;
        var open = db.Reservations.AsNoTracking()
            .Where(r => r.CheckOutDate >= today && r.Status != ReservationStatus.Cancelled);
        var icalRecords = await open.CountAsync(r => r.ImportOwner == ICalSyncService.AirbnbImportOwner, ct)
            + await db.BlockedDates.AsNoTracking().CountAsync(b => b.EndDate >= today && b.ExternalId != null
                && (b.Source == "Booking" || b.Source == "Airbnb"), ct);
        var channexRecords = await open.CountAsync(r => r.ExternalId != null && r.ExternalId.StartsWith("channex:"), ct);
        return new(status.State == ChannexActivationState.Active ? ChannelSource.Channex : icalOn ? ChannelSource.Ical : ChannelSource.Off,
            ical, status.ModuleGranted, status, icalRecords, channexRecords);
    }

    public async Task<ChannelSourceChange> ChangeAsync(ChannelSource target, bool confirmed, CancellationToken ct = default)
    {
        if (!Enum.IsDefined(target)) return Failed("Geçersiz kanal kaynağı.");
        var overview = await GetAsync(ct);
        if (target == ChannelSource.Ical && !overview.IcalAvailable) return Failed("iCal modülü bu otel için açık değil.");
        if (target == ChannelSource.Channex && !overview.ChannexAvailable) return Failed("Channex modülü bu otel için açık değil.");
        var retryRemoteClose = target != ChannelSource.Channex && overview.Channex.State == ChannexActivationState.ConnectionError;
        if (target == overview.Current && !retryRemoteClose) return new(false, false, 0, "Kanal kaynağı zaten seçili.", null);
        var leftBehind = overview.RecordsLeftBehind(target);
        if (leftBehind > 0 && !confirmed && target != overview.Current) return new(false, true, leftBehind, null, null);

        if (target == ChannelSource.Channex)
        {
            // Eksiklerin teknik listesi sahibe gösterilmez: günlüğe (Detail) gider, platform kurulum ekranı kendisi listeler.
            if (overview.Channex.Missing.Count > 0)
                return new(false, false, 0, null, ChannelProblemNotice.SetupPending,
                    "Channex kurulumu tamamlanmadı: " + string.Join(" ", overview.Channex.Missing));
            var status = await channex.RefreshAsync(db.CurrentTenantId, ct);
            if (status.State != ChannexActivationState.Active)
                return status.LastError is { Length: > 0 } technical
                    ? new(false, false, 0, null, "Rezervasyon kanalı bağlantısında sorun var; kanal kaynağı değişmedi. Destek ekibine bildirin.", technical)
                    : Failed("Channex kurulumu doğrulanamadı; kanal kaynağı değişmedi.");
            await SetIcalAsync(false, ct);
            return new(true, false, 0, "Kanal kaynağı Channex oldu. iCal içe aktarımı durduruldu.", null);
        }

        string? remoteError = null;
        if (overview.Channex.State is ChannexActivationState.Active or ChannexActivationState.ConnectionError)
            remoteError = (await channex.DeactivateAsync(db.CurrentTenantId, ct)).LastError;
        if (target == ChannelSource.Ical && !await SetIcalAsync(true, ct))
            return Failed("Channex aynı anda açıldı; iCal açılmadı. Sayfayı yenileyip yeniden deneyin.");
        if (target == ChannelSource.Off) await SetIcalAsync(false, ct);
        return new(true, false, 0, (target == ChannelSource.Ical ? "Kanal kaynağı iCal oldu." : "Kanal içe aktarımı kapatıldı.")
            + (remoteError == null ? "" : " Channex burada durdu; uzak bağlantı kapatılamadı. Destek ekibine bildirin."), null, remoteError);
    }

    // Under the source lock, so a feed already past its check finishes first and the next one sees the new value.
    private async Task<bool> SetIcalAsync(bool enabled, CancellationToken ct)
    {
        await using var transaction = db.Database.IsRelational() ? await db.Database.BeginTransactionAsync(ct) : null;
        if (enabled && !await ChannelSourceGuard.IcalMayWriteAsync(db, ct)) return false;
        if (!enabled) await ChannelSourceGuard.AcquireAsync(db, ct);
        await settings.SetValueAsync(ChannelSourceGuard.IcalSettingKey, enabled ? "true" : "false");
        if (transaction != null) await transaction.CommitAsync(ct);
        return true;
    }

    private static ChannelSourceChange Failed(string error) => new(false, false, 0, null, error);
}
