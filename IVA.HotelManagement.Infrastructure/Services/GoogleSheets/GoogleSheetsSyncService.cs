using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IVA.HotelManagement.Infrastructure.Services.GoogleSheets;

/// <summary>Otel scoped senkron. Oda/gider hücre hesabı S 9e24fcb ile aynıdır; sırlar ve hata gövdeleri sonuçlara girmez.</summary>
public sealed class GoogleSheetsSyncService(ApplicationDbContext db, ISiteSettingService settingService,
    TenantGoogleSheetsCredentialStore credentials, IGoogleSheetsClient sheetsClient, ITenantContext tenant,
    ILogger<GoogleSheetsSyncService> logger)
{
    public const string Job = "GoogleSheetsSync";
    public static string CategoryCodeKey(int categoryId) => "google_sheets_expense_category_code_" + categoryId;
    public async Task<string?> DisabledReasonAsync(CancellationToken ct = default)
    {
        if (!await db.Tenants.AnyAsync(t => t.Id == tenant.Tenant.Id && t.IsActive, ct)) return "Otel pasif.";
        var subscription = await db.TenantSubscriptions.AsNoTracking().SingleOrDefaultAsync(s => s.HotelId == tenant.Tenant.Id, ct);
        var today = DateOnly.FromDateTime(TenantTimeZone.NowIn(tenant.Tenant.TimeZoneId));
        if (SubscriptionPolicy.Evaluate(subscription, today).IsReadOnly) return "Lisans senkrona açık değil.";
        var settings = await settingService.GetAllAsync();
        if (settings.GetValueOrDefault(GoogleSheetsSettingKeys.SyncEnabled) != "true") return "Senkron kapalı.";
        if (string.IsNullOrWhiteSpace(settings.GetValueOrDefault(GoogleSheetsSettingKeys.SpreadsheetId))) return "Tablo Id'sini girin.";
        if (await credentials.ReadAsync(ct) == null) return "Servis hesabı JSON'u kayıtlı değil veya okunamıyor.";
        return null;
    }

    public async Task<GoogleSheetsSyncStatus> SyncNowAsync(CancellationToken ct = default)
    {
        if (!db.Database.IsRelational()) return await RunAsync(true, ct);
        await using var jobLock = new TenantJobLock(db);
        if (!await jobLock.TryAcquireAsync(Job, ct))
            return new(DateTime.UtcNow, true, [], "Senkron zaten çalışıyor.");
        return await RunAsync(true, ct);
    }

    internal async Task<GoogleSheetsSyncStatus> RunAsync(bool manual, CancellationToken ct)
    {
        GoogleSheetsSyncStatus status;
        try
        {
            var reason = await DisabledReasonAsync(ct);
            if (reason != null) return new(DateTime.UtcNow, manual, [], reason);
            var settings = await settingService.GetAllAsync();
            var lines = new List<GoogleSheetsSyncLine>();
            var future = Number(settings, GoogleSheetsSettingKeys.FutureMonthsToSync, 6);
            var past = Number(settings, GoogleSheetsSettingKeys.PastMonthsToSync, 1);
            var expensesTab = settings.GetValueOrDefault(GoogleSheetsSettingKeys.ExpensesTabName) ?? GoogleSheetsSettingKeys.DefaultExpensesTabName;
            var expensesMin = DateTime.TryParse(settings.GetValueOrDefault(GoogleSheetsSettingKeys.ExpensesMinDate), out var min)
                ? min.Date : new DateTime(2026, 1, 1);
            var rooms = await db.Rooms.Where(r => r.IsActive).OrderBy(r => r.RoomCode).ToListAsync(ct);
            foreach (var room in rooms)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    lines.Add(await SyncRoomAsync(db, sheetsClient, room.Id, room.RoomCode, future, past,
                        settings.GetValueOrDefault(GoogleSheetsSettingKeys.EmptyGuestCountPlaceholder) ?? GoogleSheetsSettingKeys.DefaultEmptyGuestCountPlaceholder,
                        settings.GetValueOrDefault(GoogleSheetsSettingKeys.EmptyPaymentMethodPlaceholder) ?? GoogleSheetsSettingKeys.DefaultEmptyPaymentMethodPlaceholder,
                        settings.GetValueOrDefault(GoogleSheetsSettingKeys.DefaultCurrencyLabel) ?? GoogleSheetsSettingKeys.DefaultCurrencyLabelValue));
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    logger.LogWarning("Sheets oda senkronu başarısız. ErrorType={ErrorType}", e.GetType().Name);
                    lines.Add(new(GoogleSheetsLineKind.Error, room.RoomCode + ": Google bağlantısı başarısız."));
                }
            }
            ct.ThrowIfCancellationRequested();
            try { lines.Add(await SyncExpensesAsync(db, sheetsClient, settingService, expensesTab, expensesMin, settings)); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning("Sheets gider senkronu başarısız. ErrorType={ErrorType}", e.GetType().Name);
                lines.Add(new(GoogleSheetsLineKind.Error, "Giderler: Google bağlantısı başarısız."));
            }
            status = new(DateTime.UtcNow, manual, lines);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning("Sheets senkronu başarısız. ErrorType={ErrorType}", e.GetType().Name);
            status = new(DateTime.UtcNow, manual, [], "Senkron başlayamadı.");
        }
        try
        {
            await settingService.SetValueAsync(GoogleSheetsSettingKeys.LastRun, status.Serialize());
            if (status.Outcome != GoogleSheetsSyncOutcome.Failed)
                await settingService.SetValueAsync(GoogleSheetsSettingKeys.LastSuccessUtc, status.AtUtc.ToString("o"));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        { logger.LogWarning("Sheets sonucu kaydedilemedi. ErrorType={ErrorType}", e.GetType().Name); }
        return status;
    }
    private static int Number(IReadOnlyDictionary<string, string?> settings, string key, int fallback)
        => int.TryParse(settings.GetValueOrDefault(key), out var value) ? value : fallback;

    private async Task<GoogleSheetsSyncLine> SyncRoomAsync(
        ApplicationDbContext context, IGoogleSheetsClient sheetsClient, int roomId, string roomCode,
        int futureMonths, int pastMonths,
        string emptyGuestCountPlaceholder, string emptyPaymentMethodPlaceholder, string defaultCurrencyLabel)
    {
        var rowMap = await sheetsClient.GetDateRowMapAsync(roomCode);
        if (rowMap.Count == 0)
        {
            logger.LogWarning("GoogleSheets - '{RoomCode}' sekmesinde hiç tarih satırı bulunamadı, atlanıyor.", roomCode);
            return new(GoogleSheetsLineKind.Skipped, $"{roomCode}: sekmenin A sütununda tarih satırı yok → yazılmadı");
        }

        var today = TenantTimeZone.NowIn(tenant.Tenant.TimeZoneId).Date;
        // Aralık, admin ayarına göre son N ay geriden başlar (geç gelen ödemeler "Ödenen"
        // kolonuna yansısın diye). pastMonths=0 ise davranış eskisi gibi bugünden başlar.
        // Daha eski geçmiş, sheetMinDate clamp'i ile zaten korunur.
        var rangeStart = today.AddMonths(-Math.Max(0, pastMonths));
        var rangeEnd = today.AddMonths(futureMonths);

        // Sheet'te fiilen var olan tarih aralığının dışına çıkmayalım.
        var sheetMinDate = rowMap.Keys.Min();
        var sheetMaxDate = rowMap.Keys.Max();
        if (rangeStart < sheetMinDate) rangeStart = sheetMinDate;
        if (rangeEnd > sheetMaxDate) rangeEnd = sheetMaxDate;
        if (rangeStart > rangeEnd)
        {
            // 22.10.2026: eskiden sessizdi (log yok) — sekme aralığın dışında kaldığında senkron
            // "çalışıyor" görünüp hiçbir şey yazmıyordu.
            var wantedStart = today.AddMonths(-Math.Max(0, pastMonths));
            var wantedEnd = today.AddMonths(futureMonths);
            logger.LogWarning("GoogleSheets - '{RoomCode}' sekmesindeki tarihler ({SheetMin:dd.MM.yyyy}-{SheetMax:dd.MM.yyyy}) istenen aralığa ({Start:dd.MM.yyyy}-{End:dd.MM.yyyy}) değmiyor, yazılmadı.",
                roomCode, sheetMinDate, sheetMaxDate, wantedStart, wantedEnd);
            return new(GoogleSheetsLineKind.Skipped,
                $"{roomCode}: sekmedeki tarihler ({sheetMinDate:dd.MM.yy}–{sheetMaxDate:dd.MM.yy}) istenen aralığa " +
                $"({wantedStart:dd.MM.yy}–{wantedEnd:dd.MM.yy}) değmiyor → yazılmadı");
        }

        // Bu aralığı kesen, odayı fiilen tutan tüm rezervasyonlar.
        // 12.10.2026 (Sample House geçişi): "Gelmedi" (NoShow) durumu bu servis yazıldıktan sonra
        // eklendi (Faz 6.4). Gelmedi'de misafir hiç gelmez ve kalan geceler satışa açılır —
        // müsaitlikte İptal gibi boş sayılır (iCal ve acente sorguları da böyle davranır).
        // Bu yüzden doluluk tablosunda da yer almaz.
        // ⚠️ Gelmedi'de alınan tutar tutulur (gelir = alınan); oda-gün satırı yazılmadığı için
        // bu tahsilat sheet'in doluluk tarafında GÖRÜNMEZ. Sheet'te ayrı bir "gelmedi" işareti
        // istenirse ayrı iş (açık karar).
        var reservations = await context.Reservations
            .Where(r => r.RoomId == roomId
                && r.Status != ReservationStatus.Cancelled && r.Status != ReservationStatus.NoShow
                && r.CheckOutDate > rangeStart
                && r.CheckInDate <= rangeEnd)
            .ToListAsync();

        // Gün -> rezervasyon eşlemesi. Normal şartlarda çakışma olmamalı
        // (availability kontrolleri bunu engelliyor); olursa son işlenen kazanır.
        var occupancy = new Dictionary<DateTime, IVA.HotelManagement.Core.Entities.Reservation>();
        foreach (var res in reservations)
        {
            var start = res.CheckInDate.Date < rangeStart ? rangeStart : res.CheckInDate.Date;
            var end = res.CheckOutDate.Date > rangeEnd.AddDays(1) ? rangeEnd.AddDays(1) : res.CheckOutDate.Date;
            for (var d = start; d < end; d = d.AddDays(1))
                occupancy[d] = res;
        }

        var rowsToWrite = new Dictionary<int, RoomDayRow>();
        for (var d = rangeStart; d <= rangeEnd; d = d.AddDays(1))
        {
            if (!rowMap.TryGetValue(d, out var rowNumber)) continue;

            if (occupancy.TryGetValue(d, out var res))
            {
                int nightCount = Math.Max(1, res.NightCount);
                var dailyPrice = Math.Round(res.TotalPrice / nightCount, 0, MidpointRounding.AwayFromZero);
                var dailyPaid = Math.Round(res.PaidAmount / nightCount, 0, MidpointRounding.AwayFromZero);

                rowsToWrite[rowNumber] = new RoomDayRow
                {
                    Date = d,
                    GuestName = res.GuestName,
                    GuestCount = $"{res.GuestCount} Kişi",
                    Price = dailyPrice.ToString("0"),
                    // 07.07.2026: Ödenmemiş günlerde "0" değil BOŞ yazılıyor —
                    // gerçek sheet'te ödeme alınmamışsa hücre boş bırakılıyor.
                    Paid = res.PaidAmount > 0 ? dailyPaid.ToString("0") : "",
                    Currency = res.Currency,
                    PaymentMethod = GetPaymentMethodLabel(res.PaymentMethod),
                    // 07.07.2026: NOT kolonuna elle girilen telefon/kahvaltı notlarının
                    // üzerine yazmamak için rezervasyonun kendi Notes/Telefon alanı yazılır.
                    Note = !string.IsNullOrWhiteSpace(res.Notes) ? res.Notes
                         : !string.IsNullOrWhiteSpace(res.GuestPhone) ? res.GuestPhone
                         : "",
                    Id = res.Id.ToString()
                };
            }
            else
            {
                rowsToWrite[rowNumber] = new RoomDayRow
                {
                    Date = d,
                    GuestName = "",
                    GuestCount = emptyGuestCountPlaceholder,
                    Price = "",
                    Paid = "",
                    Currency = defaultCurrencyLabel,
                    PaymentMethod = emptyPaymentMethodPlaceholder,
                    Note = "",
                    Id = ""
                };
            }
        }

        await sheetsClient.WriteRoomDaysAsync(roomCode, rowsToWrite);

        int occupiedDays = rowsToWrite.Values.Count(r => !string.IsNullOrEmpty(r.Id));
        return new(GoogleSheetsLineKind.Written,
            $"{roomCode}: {rangeStart:dd.MM.yy}–{rangeEnd:dd.MM.yy} arası {rowsToWrite.Count} gün yazıldı " +
            $"({occupiedDays} dolu gün, {reservations.Count} rezervasyon)");
    }

    private async Task<GoogleSheetsSyncLine> SyncExpensesAsync(
        ApplicationDbContext context, IGoogleSheetsClient sheetsClient, ISiteSettingService settingService,
        string expensesTabName, DateTime expensesMinDate, IReadOnlyDictionary<string, string?> settings)
    {
        var lastSyncedIdRaw = await settingService.GetValueAsync(GoogleSheetsSettingKeys.LastSyncedExpenseId);
        int.TryParse(lastSyncedIdRaw, out var lastSyncedId);

        // 07.07.2026: Sadece expensesMinDate VE SONRASI giderler senkronlanır — bu, Id
        // sırasına değil doğrudan gider tarihine dayandığı için "geçmiş veri Id'si daha
        // düşük olduğundan otomatik elenir" varsayımına ihtiyaç duymaz, daha güvenilirdir.
        var newExpenses = await context.Expenses.Include(e => e.Category)
            .Where(e => e.Id > lastSyncedId && e.Date >= expensesMinDate)
            .OrderBy(e => e.Id)
            .ToListAsync();

        if (newExpenses.Count == 0) return new(GoogleSheetsLineKind.Written, "Giderler: yeni gider yok");

        // Google'ın Append API'sindeki tablo-algılama sezgiselinin büyük boş satır
        // bırakması sorununu önlemek için, mevcut son dolu satırı A kolonundan
        // KENDİMİZ buluyoruz ve doğrudan o satırdan itibaren yazıyoruz.
        var existingDates = await sheetsClient.GetColumnValuesAsync(expensesTabName, "A");
        var lastUsedRow = existingDates.Count > 0 ? existingDates.Keys.Max() : 1; // 1 = başlık satırı varsayımı
        var startRow = lastUsedRow + 1;

        var rows = newExpenses.Select(e => new ExpenseRow
        {
            Date = e.Date,
            Category = GetExpenseCategoryLabel(settings.GetValueOrDefault(CategoryCodeKey(e.ExpenseCategoryId)) ?? e.Category.Name),
            Description = e.Description,
            Amount = e.Amount
        }).ToList();

        await sheetsClient.WriteExpenseRowsAsync(expensesTabName, startRow, rows);

        var maxId = newExpenses.Max(e => e.Id);
        await settingService.SetValueAsync(GoogleSheetsSettingKeys.LastSyncedExpenseId, maxId.ToString());
        return new(GoogleSheetsLineKind.Written, $"Giderler: {rows.Count} yeni satır ({expensesTabName}, {startRow}. satırdan)");
    }

    // 12.10.2026 (IvaPms geçişi): ödeme yöntemi ve gider kategorisi 27.09.2026'da enum'dan
    // LookupItems koduna (string) döndü. Etiketler sheet'teki gerçek metinlere bağlı olduğu için
    // panelden eklenen yeni bir kodun adı sheet'e taşınmaz, "DİĞER"/"Diğer" yazılır — eski
    // enum'un `_ =>` davranışının aynısı.
    private static string GetPaymentMethodLabel(string method) => method switch
    {
        // 07.07.2026: Gerçek sheet'te kullanılan etiketlerle birebir eşleştirildi
        // (büyük harf, "Cash" = "ELDEN ÖDEME" — "NAKİT" değil).
        PaymentMethods.Cash => "ELDEN ÖDEME",
        PaymentMethods.BankTransfer => "BANKA HAVALESİ",
        PaymentMethods.CreditCard => "KREDİ KARTI",
        PaymentMethods.BookingPayment => "BOOKING ÖDEME",
        PaymentMethods.AirbnbPayment => "AIRBNB ÖDEME",
        PaymentMethods.HotelsPayment => "HOTELS ÖDEME",
        PaymentMethods.WesternUnion => "WESTERN UNION",
        _ => "DİĞER"
    };

    private static string GetExpenseCategoryLabel(string category) => category switch
    {
        "Bills" => "Faturalar",
        "Accounting" => "Muhasebe",
        "TaxAndInsurance" => "Vergi-Bağkur",
        "MaintenanceAndFuel" => "Tadilat-Malzeme-Benzin",
        "Laundry" => "Çamaşır Yıkama",
        "Salary" => "Maaş-Personel",
        "ExtraExpense" => "Extra Harcama",
        "BreakfastCost" => "Kahvaltı Maliyeti",
        "InternalDebt" => "Borç Ödeme (İç)",
        "ExternalDebt" => "Borç Ödeme (Dış)",
        _ => "Diğer"
    };
}
