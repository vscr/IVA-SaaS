using IVA.HotelManagement.Core.Constants;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace IVA.HotelManagement.Web.Services;

/// <summary>
/// Yayın kontrol listesinin girdisini bu otelin verisinden derler (<see cref="PublishReadiness"/>). Sihirbazın özet
/// adımı ve paneldeki kontrol listesi aynı servisi kullanır. Sorgular otel kapsamlıdır (query filter).
/// </summary>
public sealed class PublishReadinessService(
    ApplicationDbContext db,
    ISiteSettingService settings,
    IMailConfigurationService mail,
    IOnlinePaymentAvailability onlinePayment)
{
    public async Task<PublishReadinessResult> EvaluateAsync() => PublishReadiness.Evaluate(await SnapshotAsync());

    public async Task<PublishReadinessSnapshot> SnapshotAsync()
    {
        var values = await settings.GetAllAsync();
        string? V(string key) => values.GetValueOrDefault(key);
        bool Has(string key) => !string.IsNullOrWhiteSpace(V(key));

        var activeRooms = await db.Rooms.AsNoTracking()
            .Where(r => r.IsActive)
            .Select(r => new { r.RoomTypeId, r.BasePrice, HasPhoto = r.Images.Any(i => !i.IsVideo) })
            .ToListAsync();
        var typeIdsWithRooms = activeRooms.Where(r => r.RoomTypeId != null).Select(r => r.RoomTypeId!.Value).Distinct().ToList();

        // Misafir sitesinde açık her ek dil için, odası olan her tipin adı çevrilmiş olmalı.
        var siteLanguages = SiteLanguages.Parse(V(SiteLanguages.SettingKey));
        var extraLanguages = (await db.Languages.AsNoTracking().Where(l => l.IsActive && !l.IsDefault)
                .OrderBy(l => l.DisplayOrder).ToListAsync())
            .Where(l => SiteLanguages.Allows(siteLanguages, l.Code, false))
            .ToList();
        var namedTypes = await db.RoomTypeTranslations.AsNoTracking()
            .Where(t => typeIdsWithRooms.Contains(t.RoomTypeId) && t.Name != null && t.Name.Trim() != "")
            .Select(t => new { t.RoomTypeId, t.LanguageId })
            .ToListAsync();
        var missingLanguages = extraLanguages
            .Where(l => typeIdsWithRooms.Any(typeId => !namedTypes.Any(n => n.RoomTypeId == typeId && n.LanguageId == l.Id)))
            .Select(l => l.Name)
            .ToList();

        var smtp = await mail.GetSettingsAsync();
        var tenantId = db.CurrentTenantId;
        var tenant = tenantId == Guid.Empty ? null
            : await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId)
                .Select(t => new { t.PackageName, t.AllowedModulesJson }).FirstOrDefaultAsync();
        var allowed = ModuleKeys.ReadAllowed(tenant?.AllowedModulesJson);
        bool Granted(string module) => SitePublication.IsTrue(V(ModuleKeys.ToSettingKey(module)));

        return new PublishReadinessSnapshot
        {
            SetupCompleted = SitePublication.IsTrue(V(SitePublication.SetupCompletedKey)),
            BusinessName = V("business_name"),
            BusinessTypeValid = BusinessTypes.Find(V(BusinessTypes.SettingKey)) != null,
            HasContact = Has("contact_phone") || Has("contact_email"),
            HasAddress = Has("contact_address"),
            RoomTypesWithActiveRooms = typeIdsWithRooms.Count,
            ActiveRooms = activeRooms.Count,
            ActiveRoomsWithoutPrice = activeRooms.Count(r => r.BasePrice <= 0),
            RulesConfirmed = SitePublication.IsTrue(V(SetupWizardState.RulesConfirmedKey)),
            OfflinePaymentMethods = PaymentMethods.OfflineOffered(values),
            OnlinePaymentReady = await onlinePayment.IsAvailableAsync(),
            LanguagesMissingTypeNames = missingLanguages,
            HasCompanyTitle = Has(SiteBranding.CompanyTitleKey),
            HasHeroImage = HeroSlides.FromSettings(values).Count > 0,
            HasLogo = Has("logo_url"),
            ActiveRoomsWithoutPhoto = activeRooms.Count(r => !r.HasPhoto),
            HasMersis = Has("legal_mersis"),
            HasKep = Has("legal_kep"),
            MailReady = smtp.IsEnabled && !string.IsNullOrWhiteSpace(smtp.Host) && !string.IsNullOrWhiteSpace(smtp.FromEmail),
            HasRoomFeatures = await db.RoomFeatures.AnyAsync(),
            IsPremium = TenantPackages.Resolve(tenant?.PackageName, allowed) == TenantPackages.Premium,
            OnlinePaymentGranted = Granted(ModuleKeys.OnlinePayment),
            ChannexGranted = Granted(ModuleKeys.ChannelChannex),
            PassportOcrGranted = Granted(ModuleKeys.PassportOcr)
        };
    }
}
