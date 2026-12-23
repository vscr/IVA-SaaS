using IVA.HotelManagement.Core.Helpers;
using System.Security.Cryptography;
using System.Text.Json;
using IVA.HotelManagement.Core.DTOs;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Application.Services;

// Heritage DashboardApprovalService (T3c-2): Bugün ekranında onay bekleyen satırın önizlemesi ve tek dokunuşla onayı.
// Önizleme gösterilen alanların özetini (sürüm) verir; onay oda kilitleri altında aynı sürümü yeniden doğrular ve
// web grubunun (ExternalId "GRP-…") bekleyen bütün odalarını tek kayıtla onaylar — odalar tek tek yarım kalmaz.
// SaaS farkı: Heritage'daki süre aşımı kontrolü yok (hedefin diğer onay yolları da sormaz; süre aşımı işi ayrı çalışır).
public sealed class DashboardApprovalService(ApplicationDbContext db, IReservationService reservations,
    TenantAvailabilityCache availability, IReservationNotificationService notifications,
    ILogger<DashboardApprovalService> logger) : IDashboardApprovalService
{
    private const string GroupKeyPrefix = ReservationGroupKey.Prefix;
    private const string Changed = "Rezervasyon bilgileri değişti veya zaten onaylandı. Önizlemeyi yeniden açıp kontrol edin.";
    public const string AgencyRequestChanged = "Talep bu sayfa açıldıktan sonra değişti veya zaten işlendi; onaylanmadı. Güncel bilgileri kontrol edip yeniden onaylayın.";

    private static bool IsGroup(string? key) => key?.StartsWith(GroupKeyPrefix, StringComparison.Ordinal) == true;

    private async Task<List<Reservation>> MembersAsync(int id, bool tracked = false)
    {
        var query = tracked ? db.Reservations : db.Reservations.AsNoTracking();
        var selected = await query.SingleOrDefaultAsync(r => r.Id == id);
        if (selected == null) return new();
        return IsGroup(selected.ExternalId)
            ? await query.Where(r => r.ExternalId == selected.ExternalId).OrderBy(r => r.Id).ToListAsync()
            : new() { selected };
    }

    // Üyelik, durum ve gösterilen rezervasyon bilgileri oda kilitleri altında yeniden karşılaştırılır.
    private static string Version(IEnumerable<Reservation> members) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(members.OrderBy(r => r.Id).Select(r => new
        {
            r.Id, r.ExternalId, r.RoomId, r.Status, r.UpdatedAt, r.CreatedAt, r.CheckInDate, r.CheckOutDate,
            r.GuestCount, r.ChildCount, r.TotalPrice, r.PaidAmount, r.GuestName, r.GuestPhone, r.GuestEmail,
            r.PaymentMethod, r.Source, r.Notes
        }))));

    public async Task<DashboardApprovalDto?> PreviewAsync(int id)
    {
        var members = await MembersAsync(id);
        if (members.Count == 0) return null;
        var result = new DashboardApprovalDto { Id = id, Version = Version(members), IsGroup = IsGroup(members[0].ExternalId) };
        foreach (var member in members)
        {
            var room = await reservations.GetConfirmationAsync(member.Id);
            if (room == null) return null;
            result.Rooms.Add(room);
        }
        // Birden çok sorguyla kurulan önizleme arada değiştiyse onay sürümü verilmez.
        if (Version(await MembersAsync(id)) != result.Version) return null;
        return result;
    }

    public Task<(bool Success, string? Error)> ApproveAsync(int id, string version) => ApproveCoreAsync(id, version, agencyOnly: false);

    // Acente A-0: "Bekleyen Acente Onayları" sayfası aynı sürüm kontrollü yolu kullanır, ama yalnız acente talebini onaylar.
    public Task<(bool Success, string? Error)> ApproveAgencyRequestAsync(int id, string version) => ApproveCoreAsync(id, version, agencyOnly: true);

    public async Task<IReadOnlyDictionary<int, string>> VersionsAsync(IEnumerable<int> ids)
    {
        var result = new Dictionary<int, string>();
        foreach (var id in ids.Distinct())
        {
            var members = await MembersAsync(id);
            if (members.Count > 0) result[id] = Version(members);
        }
        return result;
    }

    private async Task<(bool Success, string? Error)> ApproveCoreAsync(int id, string version, bool agencyOnly)
    {
        if (db.Database.CurrentTransaction != null)
            throw new InvalidOperationException("Bugün ekranı onayı kendi işlemini tamamlamalıdır.");
        var initial = await MembersAsync(id);
        if (initial.Count == 0) return (false, "Rezervasyon bulunamadı.");
        if (agencyOnly && initial.Any(r => r.AgencyId == null)) return (false, "Bu rezervasyon bir acente talebi değil.");
        var stale = agencyOnly ? AgencyRequestChanged : Changed;
        if (Version(initial) != version) return (false, stale);

        var changed = new List<Reservation>();
        var result = await RoomAllocationLock.RunAsync<(bool Success, string? Error)>(db, initial.Select(r => r.RoomId), async () =>
        {
            db.ChangeTracker.Clear();
            var current = await MembersAsync(id, tracked: true);
            // Kilit beklerken taşınan oda da sürümü değiştirir (RoomId sürümde).
            if (Version(current) != version || (agencyOnly && current.Any(r => r.AgencyId == null)))
                return (false, stale);
            changed = current.Where(r => r.Status == ReservationStatus.Pending).ToList();
            if (changed.Count == 0) return (false, stale);

            // Bütün doğrulama tek SaveChanges'tan önce; odalar tek tek onaylanmaz.
            foreach (var member in changed)
                member.Status = ReservationStatus.Confirmed;
            await db.SaveChangesAsync();
            return (true, null);
        });
        if (!result.Success) return result;

        // RunAsync işlemi tamamladı: önbellekler temizlenir ve bu yazım için tek bildirim gönderilir.
        foreach (var member in changed)
            availability.Invalidate(member.RoomId, member.CheckInDate, member.CheckOutDate);
        try
        {
            if (IsGroup(initial[0].ExternalId))
                await notifications.NotifyGroupReservationAsync(changed.Select(r => r.Id).ToList(), initial[0].TermsLanguage, isUpdate: true);
            else
                await notifications.NotifyStatusChangedAsync(id, "Pending", "Confirmed", initial[0].TermsLanguage);
        }
        catch (Exception ex) { logger.LogError(ex, "Bugün ekranı onay bildirimi gönderilemedi: {Id}", id); }
        return (true, null);
    }
}
