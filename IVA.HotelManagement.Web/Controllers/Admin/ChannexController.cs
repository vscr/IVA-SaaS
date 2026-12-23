using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Infrastructure;
using IVA.HotelManagement.Web.Models;
using IVA.HotelManagement.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Security.Claims;

namespace IVA.HotelManagement.Web.Controllers.Admin;

[Authorize(Roles = "Admin")]
[RequireModule(ModuleKeys.ChannelChannex)]
[Route("admin/ChannelManager")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ChannexController(ApplicationDbContext db, ChannexSyncService sync, ChannexRuntime runtime,
    ChannexBookingService bookings, TenantIntegrationStore store, ChannexReadbackDetailsCache readbackDetails, ChannelSupportService? ownerScreen = null) : Controller
{
    private const string Section = "Channex";

    // Otel sahibine gösterilen sade cümleler (22.11.2026). Teknik neden (ex.Message, HTTP kodu, zaman aşımı) yalnız
    // günlüğe ve platformun destek ekranına gider.
    public const string OwnerFailedMessage = "İşlem tamamlanamadı. Tekrar deneyin veya destek isteyin.";
    public const string OwnerTimeoutMessage = "İşlem zamanında tamamlanamadı. Birkaç dakika sonra tekrar deneyin.";
    private static readonly HashSet<string> OwnerSafeErrors = new(StringComparer.Ordinal)
    {
        OwnerFailedMessage, ChannelProblemNotice.Busy, ChannelProblemNotice.Rejected, ChannelProblemNotice.Owner,
        ChannelProblemNotice.SetupPending
    };

    // Sahip/platform ayrımı: bu denetleyici iki yüzeye hizmet eder.
    //  - Otel sahibi (/admin/ChannelManager, rol Admin): istek MVC hattından gelir ve aşağıdaki OnActionExecutionAsync
    //    çalışır; _ownerSurface = true olur, hata/zaman aşımı metinleri sade cümleye çevrilir, teknik neden günlüğe yazılır.
    //  - Platform süper-yöneticisi (PlatformChannelSupportController, /Platform/{tenantId}/Channex): denetleyiciyi
    //    ActivatorUtilities ile kurup yöntemleri doğrudan çağırır; bu filtre çalışmaz, _ownerSurface = false kalır ve
    //    teknik metin (ex.Message, zaman aşımı ayrıntısı) destek ekranında eskisi gibi görünür.
    private bool _ownerSurface;

    // Compatibility methods below remain the single implementation used by platform support and service tests.
    // Only this HTTP surface is restricted; no synchronization service or lock behavior is changed.
    public override async Task OnActionExecutionAsync(Microsoft.AspNetCore.Mvc.Filters.ActionExecutingContext context,
        Microsoft.AspNetCore.Mvc.Filters.ActionExecutionDelegate next)
    {
        _ownerSurface = true;
        context.ActionDescriptor.RouteValues.TryGetValue("action", out var action);
        if (action is not (nameof(Index) or nameof(LegacyIndex) or nameof(ResolveIssue) or nameof(RequestSupport)))
        {
            context.Result = HttpMethods.IsGet(Request.Method)
                ? LocalRedirect("/admin/ChannelManager") : NotFound();
            return;
        }
        if (action == nameof(ResolveIssue) && context.ActionArguments.TryGetValue("id", out var rawId) && rawId is int issueId
            && !await db.ChannelSyncIssues.AnyAsync(i => i.Id == issueId
                && new[] { "booking_modification", "cancellation_review", "overbooking", "import_conflict" }.Contains(i.IssueType)
                && i.ChannelConnection.ProviderCode == ChannexStagingMappingService.ProviderCode
                && i.ChannelConnection.ApiBaseUrl == ChannexBaseUrl
                && i.ChannelConnection.Properties.Any(p => p.ExternalPropertyId == sync.Options.PropertyId), Request.HttpContext.RequestAborted))
        {
            context.Result = NotFound();
            return;
        }
        // Güvenlik ağı: sahibin ekranına yalnız bilinen sade cümleler ulaşır; başka bir metin (ör. eski bir teknik
        // hata) günlüğe yazılır ve genel cümleyle değiştirilir.
        if (action == nameof(Index) && TempData.Peek("ChannexError") is { } shown
            && !(shown is string text && OwnerSafeErrors.Contains(text)))
        {
            Logger?.LogWarning("Owner channel screen hid a technical notice: {Reason}", shown);
            TempData["ChannexError"] = OwnerFailedMessage;
        }
        await next();
        if (action == nameof(ResolveIssue) && TempData.Peek("ChannexMessage") != null)
            TempData["ChannexMessage"] = "İncelendi olarak işaretlendi.";
    }

    private ILogger? Logger => HttpContext?.RequestServices?.GetService<ILogger<ChannexController>>();

    // Hata metni: platform destek yüzeyinde teknik metin aynen; sahip yüzeyinde neden günlüğe, sahibe sade cümle.
    private void ShowError(Exception ex, string technical)
    {
        if (!_ownerSurface) { TempData["ChannexError"] = technical; return; }
        if (ex is ChannexStagingException channel)
        {
            var notice = this.ChannelProblem(channel); // teknik neden günlüğe {Reason} ile yazılır
            TempData["ChannexError"] = channel.IsLockBusy ? notice
                : channel.IsSetupIncomplete ? ChannelProblemNotice.SetupPending : OwnerFailedMessage;
            return;
        }
        // Beklenmeyen hata: yalnız türü günlüğe (metin kişisel veri ya da bağlantı ayrıntısı taşıyabilir).
        Logger?.LogWarning("Owner channel action failed: {Reason}", ex.GetType().Name);
        TempData["ChannexError"] = OwnerFailedMessage;
    }

    // Zaman aşımı: neden LogTimeout ile günlükte; sahibe kuyruk/Channex ayrıntısı olmadan sade cümle.
    private void ShowTimeout(string key, string technical)
    {
        TempData[key] = _ownerSurface ? OwnerTimeoutMessage : technical;
        LogTimeout();
    }

    [HttpPost("RequestSupport"), ValidateAntiForgeryToken]
    public async Task<IActionResult> RequestSupport(string? note, CancellationToken ct)
    {
        var service = HttpContext.RequestServices.GetRequiredService<ChannelSupportService>();
        var model = (ChannexOperationsViewModel)((ViewResult)await Index(ct)).Model!;
        var message = await service.RequestAsync(model, note, ct);
        TempData[message == "Destek ekibine iletildi." ? "ChannexMessage" : "ChannexWarning"] = message;
        return LocalRedirect("/admin/ChannelManager#channel-support");
    }

    // --- Tek sayfa Channex ekranı: bağlantı durumu + oda eşleştirme + operasyonlar + izleme. Bağlantı bilgileri platformdan girilir ---

    // Channex rows (connection, room types, queue, inbox) are per environment; the saved environment selects them.
    private string ChannexBaseUrl => ChannexStagingClient.BaseUrlFor(sync.Options.Environment);

    [HttpGet("/Admin/Channex")]
    public IActionResult LegacyIndex() => LocalRedirectPermanent(Url.Action(nameof(Index)) + Request.QueryString);

    [HttpGet("")]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var model = await new ChannexScreenReader(db, sync, store, readbackDetails, ownerScreen)
            .ReadAsync(TempData, User.FindFirstValue(ClaimTypes.NameIdentifier), ct);
        return View("~/Views/Admin/Channex/Index.cshtml", model);
    }

    [HttpPost("ContentSync"), ValidateAntiForgeryToken]
    public Task<IActionResult> ContentSync(CancellationToken ct) => ExecuteAsync(async () =>
    {
        await EnsureActivationActiveAsync(ct);
        var result = await sync.SyncContentAsync(ct);
        if (result.Notes.Count == 0)
            return "Otel, oda ve kişi başı standart fiyat planı içerikleri senkronize edildi; geri okuma başarılı.";
        // Plans whose per_person conversion is on hold are synced in the per_room shape; never reported as converted.
        TempData["ChannexWarning"] = string.Join(" ", result.Notes);
        return "Otel, oda ve fiyat planı içerikleri senkronize edildi; geri okuma başarılı. Bazı planlar oda başı yapıda bekletiliyor (uyarıya bakın).";
    }, ct);

    [HttpPost("MigrateLegacyRatePlan"), ValidateAntiForgeryToken]
    public Task<IActionResult> MigrateLegacyRatePlan(int roomTypeId, CancellationToken ct) => ExecuteAsync(async () =>
    {
        await EnsureActivationActiveAsync(ct);
        var mappingId = await db.ChannelRoomTypes.Where(t => t.Id == roomTypeId && t.IsActive
                && t.ChannelPropertyMapping.ExternalPropertyId == sync.Options.PropertyId
                && t.ChannelPropertyMapping.ChannelConnection.ApiBaseUrl == ChannexBaseUrl)
            .Select(t => (int?)t.ChannelPropertyMappingId).SingleOrDefaultAsync(ct)
            ?? throw new ChannexStagingException("Oda tipi bu Channex bağlantısında bulunamadı.");
        return await sync.MigrateLegacyRatePlanAsync(mappingId, roomTypeId, ct);
    }, ct);

    // Karar 9 (docs/RATE_PLAN_BOARD_TYPES.md): Standart plana meal_type; yalnız bağlı OTA kanalı yokken, operatör isteğiyle.
    [HttpPost("SetMealType"), ValidateAntiForgeryToken]
    public Task<IActionResult> SetMealType(int roomTypeId, CancellationToken ct) => ExecuteAsync(async () =>
    {
        await EnsureActivationActiveAsync(ct);
        var mappingId = await db.ChannelRoomTypes.Where(t => t.Id == roomTypeId && t.IsActive
                && t.ChannelPropertyMapping.ExternalPropertyId == sync.Options.PropertyId
                && t.ChannelPropertyMapping.ChannelConnection.ApiBaseUrl == ChannexBaseUrl)
            .Select(t => (int?)t.ChannelPropertyMappingId).SingleOrDefaultAsync(ct)
            ?? throw new ChannexStagingException("Oda tipi bu Channex bağlantısında bulunamadı.");
        return await sync.SetStandardMealTypeAsync(mappingId, roomTypeId, ct);
    }, ct);

    [HttpPost("QueueFull"), ValidateAntiForgeryToken]
    public Task<IActionResult> QueueFull(CancellationToken ct) => ExecuteAsync(async () =>
    { await EnsureActivationActiveAsync(ct); await sync.PlanAsync(await sync.ConnectionAsync(ct), true, ct); return "Fiyat ve stok gönderimleri kalıcı kuyruğa alındı."; }, ct);

    [HttpPost("Run"), ValidateAntiForgeryToken]
    public Task<IActionResult> Run(CancellationToken ct) => ExecuteAsync(async () =>
    {
        if (await runtime.RunAsync(ct) is { } failure) throw new ChannexStagingException(failure);
        return "Senkronizasyon döngüsü tamamlandı. Kuyruk ve gelen kutusu sonuçlarını kontrol edin.";
    }, ct, acquireLock: false);

    [HttpPost("Doctor"), ValidateAntiForgeryToken]
    public Task<IActionResult> Doctor(CancellationToken ct) => ExecuteAsync(async () =>
    {
        var report = await runtime.DoctorReportAsync(ct);
        if (report.Readback.Details is { } details)
            readbackDetails.Store(User.FindFirstValue(ClaimTypes.NameIdentifier), details);
        if (report.Errors.Count > 0) throw new ChannexStagingException(string.Join(" ", report.Errors));
        // A partial read-back is not an error, but it must not be presented as fully verified.
        if (report.Readback.Status == ChannexReadbackStatus.Partial)
        {
            TempData["ChannexWarning"] = report.Readback.Summary;
            return "Kontrol tamamlandı: geri okunabilen değerler eşleşiyor; kuyruk ve gelen kutusu güncel. Doğrulama KISMİ; ayrıntılarda doğrulanamayan alanları inceleyin.";
        }
        if (report.Readback.Status == ChannexReadbackStatus.FullPrimary)
            return "Kontrol başarılı: örnek günlerin stok, kısıt ve ana kişi fiyatları eşleşiyor; kuyruk ve gelen kutusu güncel. " +
                "Channex okumada yalnız ana kişi sayısının fiyatını gösteriyor; diğer kişi fiyatları gönderildi ama API'den okunamıyor.";
        return "Kontrol başarılı: örnek günlerin stok ve tüm kişi fiyatları eşleşiyor; kuyruk ve gelen kutusu güncel.";
    }, ct, acquireLock: false);

    // Panel formu (Heritage) "since" alanını otelin saatiyle gönderir; saat dilimli outageStart da kabul edilir.
    [HttpPost("Recover"), ValidateAntiForgeryToken]
    public Task<IActionResult> Recover(DateTimeOffset? outageStart, CancellationToken ct, DateTime? since = null) => ExecuteAsync(async () =>
    {
        if (!ModelState.IsValid || outageStart == null && since == null)
            throw new ChannexStagingException("Geçerli bir kesinti başlangıcı girin.");
        var start = outageStart ?? await FromHotelTimeAsync(since!.Value, ct);
        var recovered = await runtime.RecoverAsync(start, ct);
        return $"Kesinti sonrası kurtarma tamamlandı: {recovered.SelectedRevisions} revizyon incelendi, " +
            $"{recovered.NewInboxRows} yeni gelen kutusu kaydı. Gelen kutusunu kontrol edin.";
    }, ct, acquireLock: false);

    private async Task<DateTimeOffset> FromHotelTimeAsync(DateTime local, CancellationToken ct)
    {
        var zoneId = await db.Tenants.AsNoTracking().Where(t => t.Id == db.CurrentTenantId).Select(t => t.TimeZoneId).SingleOrDefaultAsync(ct);
        var zone = TenantTimeZone.Resolve(zoneId);
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(unspecified))
            throw new ChannexStagingException("Bu saat otelin saat diliminde yok (yaz saati geçişi); başka bir saat seçin.");
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(unspecified, zone), TimeSpan.Zero);
    }

    [HttpPost("Retry"), ValidateAntiForgeryToken]
    public Task<IActionResult> Retry(int id, CancellationToken ct) => ExecuteAsync(async () =>
    { await EnsureActivationActiveAsync(ct); sync.Options.Validate(); await bookings.RetryAsync(id, sync.Options, ct); return "Revizyon yeniden denendi; işleme ve ACK sonucunu gelen kutusunda kontrol edin."; }, ct);

    // All callers already own the lock; RequireModule's earlier check is only fast feedback.
    private Task EnsureActivationActiveAsync(CancellationToken ct) => runtime.EnsureActiveUnderLockAsync(ct);

    [HttpGet("Revision/{id:int}")]
    public async Task<IActionResult> Revision(int id, CancellationToken ct)
    {
        var row = await db.ChannelBookingRevisions.SingleOrDefaultAsync(r => r.Id == id && r.ChannelConnection.ProviderCode == ChannexStagingMappingService.ProviderCode
            && r.ChannelConnection.Properties.Any(p => p.ExternalPropertyId == sync.Options.PropertyId), ct);
        if (row?.ProtectedPayload == null) return NotFound();
        var titles = await db.ChannelRoomTypes.AsNoTracking()
            .Where(t => t.ChannelPropertyMapping.ChannelConnectionId == row.ChannelConnectionId && t.ExternalRoomTypeId != null)
            .Select(t => new { t.ExternalRoomTypeId, t.Title }).ToListAsync(ct);
        var zoneId = await db.Tenants.AsNoTracking().Where(t => t.Id == db.CurrentTenantId).Select(t => t.TimeZoneId).SingleOrDefaultAsync(ct);
        var model = new ChannexRevisionViewModel
        {
            Row = row,
            Booking = bookings.ReadPayload(row),
            HotelTimeZone = TenantTimeZone.Resolve(zoneId)
        };
        foreach (var title in titles) model.RoomTypeTitles.TryAdd(title.ExternalRoomTypeId!, title.Title);
        return View("~/Views/Admin/Channex/Revision.cshtml", model);
    }

    [HttpPost("ResolveIssue"), ValidateAntiForgeryToken]
    public Task<IActionResult> ResolveIssue(int id, CancellationToken ct) => ExecuteAsync(async () =>
    {
        var issue = await db.ChannelSyncIssues.SingleOrDefaultAsync(i => i.Id == id && i.ChannelConnection.ProviderCode == ChannexStagingMappingService.ProviderCode
            && i.ChannelConnection.Properties.Any(p => p.ExternalPropertyId == sync.Options.PropertyId), ct) ?? throw new ChannexStagingException("Uyarı bulunamadı.");
        if (issue.IssueType == ChannexSyncService.SaleHoldIssue)
            throw new ChannexStagingException("Satış koruması elle kaldırılamaz; fiyat ve stok Channex'ten tam geri okununca otomatik kaldırılır.");
        if (issue.IssueType == ChannexCycleHealth.OutageIssueType)
            throw new ChannexStagingException("Channex kesinti uyarısı başarılı bir senkronizasyon turuyla otomatik kapanır.");
        issue.IsResolved = true; issue.ResolvedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        if ((issue.IssueType is "booking_modification" or "cancellation_review" or "overbooking")
            && !await db.ChannelSyncIssues.AnyAsync(i => i.ChannelConnectionId == issue.ChannelConnectionId && i.ExternalReference == issue.ExternalReference && !i.IsResolved, ct))
            foreach (var row in await db.ChannelBookingRevisions.Where(r => r.ChannelConnectionId == issue.ChannelConnectionId && r.ExternalBookingId == issue.ExternalReference).ToListAsync(ct)) row.RequiresReview = false;
        await db.SaveChangesAsync(ct);
        return "Uyarı incelendi/çözüldü olarak işaretlendi. Rezervasyon bilgileri bu işlemle değiştirilmez.";
    }, ct);

    // --- Oda tipi (aggregation) yönetimi: fiziksel odaları Channex oda tiplerine grupla ---

    [HttpGet("RoomTypes")]
    public async Task<IActionResult> RoomTypes(CancellationToken ct)
    {
        var model = new ChannexRoomTypesViewModel { Message = TempData["ChannexMessage"] as string, Error = TempData["ChannexError"] as string };
        model.Configured = !string.IsNullOrWhiteSpace(sync.Options.ApiKey) && Guid.TryParse(sync.Options.PropertyId, out _);
        if (!model.Configured)
        {
            return View("~/Views/Admin/Channex/RoomTypes.cshtml", model);
        }
        var property = await FindLocalPropertyAsync(ct);
        if (property == null) return View("~/Views/Admin/Channex/RoomTypes.cshtml", model);
        model.Initialized = true;
        var types = await db.ChannelRoomTypes.Include(t => t.Members).ThenInclude(m => m.Room)
            .AsNoTracking()
            .Where(t => t.IsActive && t.ChannelPropertyMappingId == property.Id).OrderBy(t => t.Code).ToListAsync(ct);
        var restrictions = await db.ChannelStayRestrictions.AsNoTracking()
            .Where(r => r.ChannelRoomType.ChannelPropertyMappingId == property.Id)
            .OrderBy(r => r.StartDate).ToListAsync(ct);
        // OTA'da satılan IVA planlarının oda tipi başına Channex eşlemeleri (yalnız yerel kayıt; uzak doğrulama Doctor'dadır).
        var soldMappings = await db.ChannelRoomTypeRatePlans.AsNoTracking()
            .Where(m => m.ChannelRoomType.ChannelPropertyMappingId == property.Id).ToListAsync(ct);
        var ratePlans = await db.RatePlans.AsNoTracking().OrderBy(p => p.SortOrder).ThenBy(p => p.Id).ToListAsync(ct);
        IReadOnlyDictionary<int, ChannexContentState>? remoteStates = null;
        IReadOnlyDictionary<int, ChannexPendingBinding>? bindings = null;
        try
        {
            await using var gate = new ChannexDatabaseLock(db);
            await gate.AcquireAsync(ct);
            await EnsureActivationActiveAsync(ct);
            remoteStates = await sync.InspectContentAsync(property.Id, ct);
            model.RemoteChecked = true;
            // Candidate discovery also calls the remote API, so keep it inside the same guarded lock.
            if (remoteStates.Values.Any(s => s == ChannexContentState.ReconciliationRequired))
                try { bindings = await sync.PendingBindingsAsync(property.Id, ct); }
                catch (Exception ex) when (ex is ChannexStagingException or HttpRequestException
                    || ex is TaskCanceledException && !ct.IsCancellationRequested) { /* keep page usable */ }
        }
        // A worker push or booking pull holds the lock: nothing is wrong and nothing was removed, so no error box.
        catch (ChannexStagingException ex) when (ex.IsLockBusy) { model.RemoteCheckBusy = true; }
        catch (Exception ex) when (ex is ChannexStagingException or HttpRequestException
            || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            var inspectionError = ex is ChannexStagingException ? ex.Message : "Channex envanterine erişilemedi.";
            model.Error = string.IsNullOrWhiteSpace(model.Error)
                ? $"Uzak oda tipi durumu doğrulanamadı: {inspectionError}"
                : $"{model.Error} Uzak oda tipi durumu doğrulanamadı: {inspectionError}";
        }
        // Binding needs and ownership-safe candidates for pending (reconcile) rows come from the live remote
        // inventory: a stored but remotely deleted id still needs a binding. Only fetched when a row needs
        // reconciliation; on failure no binding form is offered (it could not be validated) and the page stays usable.
        foreach (var t in types)
        {
            var members = t.Members.Where(m => m.IsActive && m.Room != null).OrderBy(m => m.Room.RoomCode).ToList();
            var leader = members.Select(m => m.Room).FirstOrDefault();
            var state = ChannexContentState.New;
            var stateKnown = remoteStates?.TryGetValue(t.Id, out state) == true;
            var row = new ChannexRoomTypesViewModel.RoomTypeRow
            {
                Id = t.Id, Code = t.Code, Title = t.Title,
                Synced = stateKnown && state == ChannexContentState.Healthy,
                RemoteStatusKnown = stateKnown,
                LegacyMigrationPending = ChannexSyncService.IsLegacyMigrationPending(t),
                RepairKind = ChannexSyncService.IsLegacyMigrationPending(t) ? null
                    : state == ChannexContentState.RoomTypeMissing ? "room"
                    : state == ChannexContentState.RatePlanMissing ? "rate"
                    : state == ChannexContentState.ReconciliationRequired ? "reconcile" : null,
                RemoteMismatch = stateKnown && state == ChannexContentState.Mismatch,
                // Never delete a synced type or one with an ambiguous pending create (would drop evidence).
                CanDelete = t.ExternalRoomTypeId == null && t.ExternalRatePlanId == null
                    && !t.RoomTypeCreatePending && !t.RatePlanCreatePending,
                NeedsRoomBinding = bindings?.TryGetValue(t.Id, out var need) == true && need.NeedsRoomBinding,
                NeedsRateBinding = bindings?.TryGetValue(t.Id, out var rateNeed) == true && rateNeed.NeedsRateBinding,
                MemberCount = members.Count,
                Homogeneous = leader == null || members.All(m => m.Room.Capacity == leader.Capacity && m.Room.BaseGuestCount == leader.BaseGuestCount && m.Room.ExtraGuestPrice == leader.ExtraGuestPrice),
                Members = members.Select(m => new ChannexRoomTypesViewModel.MemberRow
                {
                    MemberId = m.Id, RoomId = m.RoomId, RoomCode = m.Room.RoomCode, RoomName = m.Room.Name,
                    Capacity = m.Room.Capacity, BaseGuestCount = m.Room.BaseGuestCount, BasePrice = m.Room.BasePrice
                }).ToList(),
                Restrictions = restrictions.Where(r => r.ChannelRoomTypeId == t.Id)
                    .Select(r => new ChannexRoomTypesViewModel.RestrictionRow { Id = r.Id, StartDate = r.StartDate, EndDate = r.EndDate,
                        MinStayArrival = r.MinStayArrival, ClosedToArrival = r.ClosedToArrival, ClosedToDeparture = r.ClosedToDeparture }).ToList()
            };
            row.Plans = SoldPlanRows(t, members.Count > 0, soldMappings, ratePlans);
            if (bindings?.TryGetValue(t.Id, out var binding) == true)
                row.ReconcileCandidates = binding.Candidates
                    .Select(c => new ChannexRoomTypesViewModel.CandidateRow { RemoteId = c.RemoteId, Kind = c.Kind, Summary = c.Summary })
                    .ToList();
            model.Types.Add(row);
        }
        model.AssignableRooms = (await db.Rooms.AsNoTracking().Where(r => r.IsActive).OrderBy(r => r.RoomCode).ToListAsync(ct))
            .Select(r => new ChannexRoomTypesViewModel.RoomOption { RoomId = r.Id, Label = $"{r.RoomCode} — {r.Name} (kap. {r.Capacity})" }).ToList();
        return View("~/Views/Admin/Channex/RoomTypes.cshtml", model);
    }

    // Standart her zaman ilk satırdır; ardından eşlemesi olan ya da OTA'da satılması istenen IVA planları.
    private static List<ChannexRoomTypesViewModel.PlanRow> SoldPlanRows(ChannelRoomType type, bool hasRooms,
        List<ChannelRoomTypeRatePlan> mappings, List<RatePlan> plans)
    {
        var rows = new List<ChannexRoomTypesViewModel.PlanRow>
        {
            new() { Name = "Standart", Standard = true, Title = type.RatePlanDisplayName, ExternalRatePlanId = type.ExternalRatePlanId,
                Status = type.ExternalRatePlanId == null ? "Oluşturulmadı" : "Her zaman gönderilir",
                Badge = type.ExternalRatePlanId == null ? "text-bg-secondary" : "text-bg-success" }
        };
        if (type.ExternalRoomTypeId == null) return rows;
        var own = mappings.Where(m => m.ChannelRoomTypeId == type.Id).ToList();
        var planIds = own.Select(m => m.RatePlanId).Concat(plans.Where(p => p.IsActive && p.SellOnChannels).Select(p => p.Id)).Distinct();
        foreach (var planId in planIds)
        {
            var plan = plans.SingleOrDefault(p => p.Id == planId);
            var mapping = own.SingleOrDefault(m => m.RatePlanId == planId);
            var sold = plan is { IsActive: true, SellOnChannels: true };
            var (status, badge) = mapping?.CreatePending == true ? ("Oluşturma sonucu belirsiz; senkron kanıtla uzlaştırır", "text-bg-warning")
                : mapping?.ExternalRatePlanId == null ? (sold && hasRooms ? "Channex'te oluşturulmayı bekliyor" : "Oluşturulmadı", "text-bg-secondary")
                : plan == null ? ("IVA planı silindi; OTA'da satışa kapalı (stop_sell)", "text-bg-danger")
                : !sold ? ("OTA'da satışa kapalı (stop_sell)", "text-bg-danger")
                : ("OTA'da satışta", "text-bg-success");
            rows.Add(new()
            {
                Name = plan?.Name ?? $"Silinmiş plan #{planId}", Title = mapping?.Title, ExternalRatePlanId = mapping?.ExternalRatePlanId,
                MealType = mapping?.MealType, Status = status, Badge = badge
            });
        }
        return rows;
    }

    [HttpPost("RoomTypes/SaveRestriction"), ValidateAntiForgeryToken]
    public Task<IActionResult> SaveRestriction(int typeId, int id, DateOnly startDate, DateOnly endDate,
        int minStayArrival, bool closedToArrival, bool closedToDeparture, CancellationToken ct) => MutateRoomTypesAsync(async property =>
    {
        if (startDate == default || endDate == default || endDate < startDate || endDate.DayNumber - startDate.DayNumber > 365)
            throw new ChannexStagingException("Tarih aralığı geçerli ve en fazla 366 gün olmalıdır.");
        if (endDate < sync.Options.Today)
            throw new ChannexStagingException("Geçmişte biten bir OTA kuralı kaydedilemez.");
        if (minStayArrival < 1 || minStayArrival > 365)
            throw new ChannexStagingException("Minimum konaklama 1 ile 365 gece arasında olmalıdır.");
        var type = await db.ChannelRoomTypes.SingleOrDefaultAsync(t => t.Id == typeId && t.IsActive
            && t.ChannelPropertyMappingId == property.Id, ct)
            ?? throw new ChannexStagingException("Oda tipi bu otelde bulunamadı.");
        if (string.IsNullOrWhiteSpace(type.ExternalRoomTypeId) || string.IsNullOrWhiteSpace(type.ExternalRatePlanId))
            throw new ChannexStagingException("Önce oda tipini Channex ile senkronize edin.");
        var conflict = await db.ChannelStayRestrictions.AnyAsync(r => r.ChannelRoomTypeId == typeId && r.Id != id
            && r.StartDate <= endDate && r.EndDate >= startDate, ct);
        if (conflict) throw new ChannexStagingException("Bu oda tipinde çakışan bir tarih kuralı var.");
        var rule = id == 0 ? new ChannelStayRestriction { ChannelRoomTypeId = typeId }
            : await db.ChannelStayRestrictions.SingleOrDefaultAsync(r => r.Id == id && r.ChannelRoomTypeId == typeId, ct)
                ?? throw new ChannexStagingException("Kural bu oda tipinde bulunamadı.");
        var previousWithinHorizon = id != 0 && rule.StartDate < sync.Options.Today.AddDays(sync.Options.HorizonDays)
            && rule.EndDate >= sync.Options.Today;
        var previousNondefault = rule.MinStayArrival != 1 || rule.ClosedToArrival || rule.ClosedToDeparture;
        rule.StartDate = startDate; rule.EndDate = endDate; rule.MinStayArrival = minStayArrival;
        rule.ClosedToArrival = closedToArrival; rule.ClosedToDeparture = closedToDeparture;
        if (id == 0) db.ChannelStayRestrictions.Add(rule);
        await db.SaveChangesAsync(ct);
        await EnsureActivationActiveAsync(ct);
        await sync.PlanAsync(await sync.ConnectionAsync(ct), false, ct);
        if (!previousNondefault && minStayArrival == 1 && !closedToArrival && !closedToDeparture)
            return "Varsayılan açık kural kaydedildi; değişen OTA kısıt değeri olmadığı için kısıt işi oluşmadı.";
        return previousWithinHorizon || startDate < sync.Options.Today.AddDays(sync.Options.HorizonDays)
            ? "Kısıt kaydedildi; ufuktaki değişen günler ARI kuyruğuna alındı."
            : "Kısıt kaydedildi; başlangıç günü senkronizasyon ufkuna girdiğinde ARI kuyruğuna alınacak.";
    }, ct);

    [HttpPost("RoomTypes/DeleteRestriction"), ValidateAntiForgeryToken]
    public Task<IActionResult> DeleteRestriction(int typeId, int id, CancellationToken ct) => MutateRoomTypesAsync(async property =>
    {
        var rule = await db.ChannelStayRestrictions.SingleOrDefaultAsync(r => r.Id == id && r.ChannelRoomTypeId == typeId
            && r.ChannelRoomType.ChannelPropertyMappingId == property.Id, ct)
            ?? throw new ChannexStagingException("Kural bu otelde bulunamadı.");
        var withinHorizon = rule.StartDate < sync.Options.Today.AddDays(sync.Options.HorizonDays)
            && rule.EndDate >= sync.Options.Today;
        db.ChannelStayRestrictions.Remove(rule);
        await db.SaveChangesAsync(ct);
        await EnsureActivationActiveAsync(ct);
        await sync.PlanAsync(await sync.ConnectionAsync(ct), false, ct);
        return withinHorizon
            ? "Kısıt silindi; ufuktaki önceki değerler 1 gece ve açık giriş/çıkış olarak sıfırlanmak üzere kuyruğa alındı."
            : "Kısıt silindi; bu tarih aralığı güncel senkronizasyon ufkunun dışında olduğu için ARI işi oluşmadı.";
    }, ct);

    [HttpPost("RoomTypes/Initialize"), ValidateAntiForgeryToken]
    public Task<IActionResult> InitializeRoomTypes(CancellationToken ct) => MutateChannexAsync(async () =>
    {
        await EnsureActivationActiveAsync(ct);
        var connection = await sync.ConnectionAsync(ct);
        var propertyId = Guid.Parse(sync.Options.PropertyId).ToString("D");
        var property = connection.Properties.Single(p => p.ExternalPropertyId == propertyId);
        await sync.EnsureRoomTypesAsync(property, ct);
        return "Channex bağlantısı ve tekil oda tipleri hazırlandı. Artık odaları güvenle gruplayabilirsiniz.";
    }, nameof(RoomTypes), ct);

    [HttpPost("RoomTypes/Create"), ValidateAntiForgeryToken]
    public Task<IActionResult> CreateRoomType(string title, CancellationToken ct) => MutateRoomTypesAsync(async property =>
    {
        title = (title ?? "").Trim();
        if (title.Length == 0) throw new ChannexStagingException("Oda tipi adı zorunludur.");
        var code = await UniqueCodeAsync(property.Id, title, ct);
        db.ChannelRoomTypes.Add(new ChannelRoomType { ChannelPropertyMappingId = property.Id, Code = code, Title = title[..Math.Min(200, title.Length)], IsActive = true });
        await db.SaveChangesAsync(ct);
        return $"'{title}' oda tipi oluşturuldu. Odaları ekleyip içerik senkronu çalıştırın.";
    }, ct);

    [HttpPost("RoomTypes/Rename"), ValidateAntiForgeryToken]
    public Task<IActionResult> RenameRoomType(int id, string title, CancellationToken ct) => MutateRoomTypesAsync(async property =>
    {
        title = (title ?? "").Trim();
        if (title.Length == 0) throw new ChannexStagingException("Oda tipi adı zorunludur.");
        var type = await db.ChannelRoomTypes.SingleOrDefaultAsync(t => t.Id == id && t.ChannelPropertyMappingId == property.Id, ct)
            ?? throw new ChannexStagingException("Oda tipi bulunamadı.");
        type.Title = title[..Math.Min(200, title.Length)];
        await db.SaveChangesAsync(ct);
        return "Oda tipi adı güncellendi. Değişiklik bir sonraki içerik senkronunda Channex'e yansır.";
    }, ct);

    [HttpPost("RoomTypes/AddMember"), ValidateAntiForgeryToken]
    public Task<IActionResult> AddRoomTypeMember(int typeId, int roomId, CancellationToken ct) => MutateRoomTypesAsync(async property =>
    {
        var type = await db.ChannelRoomTypes.Include(t => t.Members).ThenInclude(m => m.Room)
            .SingleOrDefaultAsync(t => t.Id == typeId && t.ChannelPropertyMappingId == property.Id && t.IsActive, ct)
            ?? throw new ChannexStagingException("Oda tipi bulunamadı.");
        var room = await db.Rooms.SingleOrDefaultAsync(r => r.Id == roomId && r.IsActive, ct)
            ?? throw new ChannexStagingException("Oda bulunamadı.");
        var leader = type.Members.Where(m => m.IsActive).Select(m => m.Room).FirstOrDefault();
        if (leader != null && (leader.Capacity != room.Capacity || leader.BaseGuestCount != room.BaseGuestCount || leader.ExtraGuestPrice != room.ExtraGuestPrice))
            throw new ChannexStagingException("Bu oda, tipteki odalarla aynı kapasite ve occupancy'ye sahip değil. Aynı özellikteki odaları gruplayın.");
        if (type.Members.Any(m => m.IsActive && m.RoomId == roomId))
            throw new ChannexStagingException("Oda zaten bu tipte.");
        var current = await db.ChannelRoomTypeMembers
            .Where(m => m.IsActive && m.RoomId == roomId && m.ChannelRoomType.ChannelPropertyMappingId == property.Id).ToListAsync(ct);
        db.ChannelRoomTypeMembers.RemoveRange(current);
        db.ChannelRoomTypeMembers.Add(new ChannelRoomTypeMember { ChannelRoomTypeId = type.Id, RoomId = roomId, IsActive = true });
        await db.SaveChangesAsync(ct);
        await CleanupEmptyTypesAsync(property.Id, ct);
        return $"{room.RoomCode} → '{type.Title}' tipine eklendi. Değişiklikten sonra içerik senkronu çalıştırın.";
    }, ct);

    [HttpPost("RoomTypes/RemoveMember"), ValidateAntiForgeryToken]
    public Task<IActionResult> RemoveRoomTypeMember(int memberId, CancellationToken ct) => MutateRoomTypesAsync(async property =>
    {
        var member = await db.ChannelRoomTypeMembers.Include(m => m.Room)
            .SingleOrDefaultAsync(m => m.Id == memberId && m.ChannelRoomType.ChannelPropertyMappingId == property.Id, ct)
            ?? throw new ChannexStagingException("Kayıt bulunamadı.");
        db.ChannelRoomTypeMembers.Remove(member);
        await db.SaveChangesAsync(ct);
        await CleanupEmptyTypesAsync(property.Id, ct);
        return $"{member.Room.RoomCode} tipten çıkarıldı; sonraki senkronda kendi tekil tipini alır.";
    }, ct);

    [HttpPost("RoomTypes/Delete"), ValidateAntiForgeryToken]
    public Task<IActionResult> DeleteRoomType(int id, CancellationToken ct) => MutateRoomTypesAsync(async property =>
    {
        var type = await db.ChannelRoomTypes.SingleOrDefaultAsync(t => t.Id == id && t.ChannelPropertyMappingId == property.Id, ct)
            ?? throw new ChannexStagingException("Oda tipi bulunamadı.");
        if (type.ExternalRoomTypeId != null || type.ExternalRatePlanId != null)
            throw new ChannexStagingException("Channex'e senkronize edilmiş tip silinemez. Odalarını başka tipe taşıyın; boşalan tip otomatik kapatılır (availability 0).");
        if (type.RoomTypeCreatePending || type.RatePlanCreatePending)
            throw new ChannexStagingException("Bu tipte belirsiz (bekleyen) bir Channex oluşturma işlemi var; silmek kanıt kaydını yok eder. Önce 'Yeniden oluştur' veya elle eşleştirme ile durumu çözün.");
        db.ChannelRoomTypes.Remove(type);
        await db.SaveChangesAsync(ct);
        return "Oda tipi silindi.";
    }, ct);

    [HttpPost("RoomTypes/Repair"), ValidateAntiForgeryToken]
    public Task<IActionResult> RepairRoomType(int id, CancellationToken ct) => MutateRoomRepairAsync(async property =>
    {
        await EnsureActivationActiveAsync(ct);
        var result = await sync.RepairContentAsync(property.Id, id, ct);
        var message = result.Changed
            ? result.PreviousState == ChannexContentState.RoomTypeMissing
                ? "Silinen Channex oda tipi ve standart fiyat planı yeniden oluşturuldu; geri okuma doğrulandı ve tam fiyat/stok gönderimi kuyruğa alındı."
                : result.PreviousState == ChannexContentState.RatePlanMissing
                    ? "Silinen Channex standart fiyat planı yeniden oluşturuldu; oda tipi korundu, geri okuma doğrulandı ve tam fiyat/stok gönderimi kuyruğa alındı."
                    : "Belirsiz Channex oluşturma sonucu uzlaştırıldı; geri okuma doğrulandı ve tam fiyat/stok gönderimi kuyruğa alındı."
            : "Uzak oda tipi ve fiyat planı zaten sağlam; değişiklik yapılmadı.";
        return result.OccupancyPricingNote == null ? message : message + " Ancak: " + result.OccupancyPricingNote;
    }, ct);

    // Controlled manual resolution: the admin reviews the offered candidates and explicitly binds the
    // correct remote record(s) to a pending type. Server-side validation rejects foreign/claimed/mismatched ids.
    [HttpPost("RoomTypes/BindPending"), ValidateAntiForgeryToken]
    public Task<IActionResult> BindPendingRoomType(int id, string? remoteRoomTypeId, string? remoteRatePlanId, CancellationToken ct) =>
        MutateRoomRepairAsync(async property =>
        {
            await EnsureActivationActiveAsync(ct);
            var result = await sync.BindPendingRemoteAsync(property.Id, id, remoteRoomTypeId, remoteRatePlanId, ct);
            return result.RatePlanRepairRequired
                ? "Oda tipi elle eşleştirildi ve geri okuma doğrulandı. Fiyat planı eski oda tipiyle birlikte silinmiş; bu tip için 'Yeniden oluştur' ile fiyat planını oluşturun."
                : "Belirsiz Channex kaydı elle eşleştirildi; geri okuma doğrulandı ve tam fiyat/stok gönderimi kuyruğa alındı.";
        }, ct);

    // Empty types that were never synced can be safely removed; emptied synced types stay active so the
    // sync loop pushes availability 0 (closes them on the OTA side instead of leaving stale inventory).
    // A type with an ambiguous (pending) create is NEVER auto-removed: that would destroy the durable
    // ownership evidence and risk an orphan remote record. Room moves/membership edits keep that history.
    private async Task CleanupEmptyTypesAsync(int propertyMappingId, CancellationToken ct)
    {
        var empty = await db.ChannelRoomTypes.Where(t => t.ChannelPropertyMappingId == propertyMappingId && t.IsActive && !t.Members.Any(m => m.IsActive)).ToListAsync(ct);
        var removable = empty.Where(t => t.ExternalRoomTypeId == null && t.ExternalRatePlanId == null
            && !t.RoomTypeCreatePending && !t.RatePlanCreatePending).ToList();
        if (removable.Count > 0) { db.ChannelRoomTypes.RemoveRange(removable); await db.SaveChangesAsync(ct); }
    }

    private async Task<string> UniqueCodeAsync(int propertyMappingId, string title, CancellationToken ct)
    {
        var baseCode = new string(title.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        if (baseCode.Length == 0) baseCode = "tip";
        if (baseCode.Length > 90) baseCode = baseCode[..90];
        var code = baseCode;
        for (var i = 2; await db.ChannelRoomTypes.AnyAsync(t => t.ChannelPropertyMappingId == propertyMappingId && t.Code == code, ct); i++)
            code = $"{baseCode}-{i}";
        return code;
    }

    private async Task<ChannelPropertyMapping?> FindLocalPropertyAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sync.Options.ApiKey) || !Guid.TryParse(sync.Options.PropertyId, out var pid)) return null;
        var propertyId = pid.ToString("D");
        var baseUrl = ChannexBaseUrl;
        var connection = await db.ChannelConnections.AsNoTracking().Include(c => c.Properties)
            .SingleOrDefaultAsync(c => c.ProviderCode == ChannexStagingMappingService.ProviderCode && c.ApiBaseUrl == baseUrl && c.Properties.Any(p => p.ExternalPropertyId == propertyId), ct);
        return connection?.Properties.Single(p => p.ExternalPropertyId == propertyId);
    }

    private async Task<IActionResult> MutateRoomTypesAsync(Func<ChannelPropertyMapping, Task<string>> action, CancellationToken ct)
    {
        return await MutateChannexAsync(async () =>
        {
            var property = await db.ChannelPropertyMappings
                .SingleOrDefaultAsync(p => p.ChannelConnection.ProviderCode == ChannexStagingMappingService.ProviderCode && p.ChannelConnection.ApiBaseUrl == ChannexBaseUrl
                    && p.ExternalPropertyId == sync.Options.PropertyId, ct)
                ?? throw new ChannexStagingException("Önce bu ekrandaki 'Oda tiplerini hazırla' işlemini çalıştırın.");
            return await action(property);
        }, nameof(RoomTypes), ct);
    }

    // Remote creates are a durable saga rather than one database transaction: the pending marker is
    // committed before POST so a lost response or a later local save failure can never trigger a blind retry.
    private async Task<IActionResult> MutateRoomRepairAsync(Func<ChannelPropertyMapping, Task<string>> action, CancellationToken ct)
    {
        await using var gate = new ChannexDatabaseLock(db);
        try
        {
            await gate.AcquireAsync(ct);
            var property = await db.ChannelPropertyMappings
                .SingleOrDefaultAsync(p => p.ChannelConnection.ProviderCode == ChannexStagingMappingService.ProviderCode && p.ChannelConnection.ApiBaseUrl == ChannexBaseUrl
                    && p.ExternalPropertyId == sync.Options.PropertyId, ct)
                ?? throw new ChannexStagingException("Önce bu ekrandaki 'Oda tiplerini hazırla' işlemini çalıştırın.");
            TempData["ChannexMessage"] = await action(property);
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (IsRemoteTimeout(ex, ct))
        {
            // Oluşturma saga'sı: bekleyen işaret POST'tan önce kalıcı; yeniden denemede uzlaştırılır, körlemesine POST olmaz.
            db.ChangeTracker.Clear();
            ShowTimeout("ChannexError", RepairTimeoutMessage);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            db.ChangeTracker.Clear();
            ShowError(ex, ex is ChannexStagingException or IntegrationCredentialException
                ? ex.Message : "İşlem tamamlanamadı.");
        }
        return RedirectToAction(nameof(RoomTypes));
    }

    // The Channex lock is a PostgreSQL session lock on this request's connection and the transaction runs on that same
    // connection, so everything the action writes through this DbContext is covered by one lock owner. EF InMemory has
    // neither (tests), exactly like ChannexActivationService.WithTenantLockAsync.
    private async Task<IActionResult> MutateChannexAsync(Func<Task<string>> action, string redirectAction, CancellationToken ct)
    {
        await using var gate = new ChannexDatabaseLock(db);
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? transaction = null;
        try
        {
            if (db.Database.IsRelational())
            {
                await gate.AcquireAsync(ct);
                transaction = await db.Database.BeginTransactionAsync(ct);
            }
            TempData["ChannexMessage"] = await action();
            await db.SaveChangesAsync(ct);
            if (transaction != null) await transaction.CommitAsync(ct);
        }
        catch (Exception ex) when (IsRemoteTimeout(ex, ct))
        {
            // Yerel değişiklikler tek işlemde; zaman aşımında hiçbiri kalmaz.
            if (transaction != null) await transaction.RollbackAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
            ShowTimeout("ChannexError", TimeoutMessage);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (transaction != null) await transaction.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            ShowError(ex, ex is ChannexStagingException or IntegrationCredentialException or ArgumentException or FormatException or TimeZoneNotFoundException
                ? ex.Message : "İşlem tamamlanamadı.");
        }
        finally
        {
            if (transaction != null) await transaction.DisposeAsync();
        }
        return RedirectToAction(redirectAction);
    }

    private async Task<IActionResult> ExecuteAsync(Func<Task<string>> action, CancellationToken ct, bool acquireLock = true)
    {
        await using var gate = new ChannexDatabaseLock(db);
        try
        {
            if (acquireLock) await gate.AcquireAsync(ct);
            TempData["ChannexMessage"] = await action();
        }
        catch (Exception ex) when (IsRemoteTimeout(ex, ct))
        {
            ShowTimeout("ChannexWarning", TimeoutMessage);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ShowError(ex, ex is ChannexStagingException ? ex.Message : "Channex işlemi tamamlanamadı. Yapılandırma, migration ve API erişimini kontrol edin.");
            // Yalnız güvenli alanlar: HTTP kodu, Channex kodu ve doğrulama özeti (alan + kısa mesaj).
            if (ex is ChannexStagingException { HttpStatus: not null } remote)
                Logger?.LogWarning(
                    "Channex operator action rejected: {HttpStatus} {ChannexCode} {ChannexDetails}", remote.HttpStatus, remote.Code, remote.Details);
        }
        return RedirectToAction(nameof(Index));
    }

    // Channex geç yanıt verince HttpClient zaman aşımı TaskCanceledException atar; istek iptal edilmemiştir. Kullanıcı
    // isteği bıraktıysa (RequestAborted) iptal yayılır: yanıtı okuyacak kimse yok, sayfa gösterilmez.
    public static bool IsRemoteTimeout(Exception ex, CancellationToken requestAborted) =>
        ex is OperationCanceledException && !requestAborted.IsCancellationRequested;

    public const string TimeoutMessage = "Channex zamanında yanıt vermedi (zaman aşımı). Tamamlanmayan fiyat/stok gönderimleri kuyrukta kalır ve " +
        "sonraki döngüde yeniden denenir; birkaç dakika sonra tekrar deneyin.";
    public const string RepairTimeoutMessage = "Channex zamanında yanıt vermedi (zaman aşımı). Yarım kalan oluşturma kayıtlı olarak bekler; " +
        "birkaç dakika sonra aynı işlemi tekrar deneyin, IVA önce Channex'teki sonucu okuyup uzlaştırır (ikinci kayıt açılmaz).";

    // Yalnız işlem adı: istek gövdesi, anahtar ya da misafir verisi loglanmaz.
    private void LogTimeout() =>
        Logger?.LogWarning(
            "Channex operator action timed out: {Action}", ControllerContext.ActionDescriptor?.ActionName);
}
