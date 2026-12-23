using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Enums;
using IVA.HotelManagement.Core.Helpers;
using IVA.HotelManagement.Core.Interfaces;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;

namespace IVA.HotelManagement.Infrastructure.Data;

public static class DbSeeder
{
    // =====================================================================
    // ANA GİRİŞ NOKTASI
    // =====================================================================
    public static async Task SeedAsync(IServiceProvider serviceProvider, bool applyMigrations = true)
    {
        using var scope = serviceProvider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var roleManager = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        var configuration = scope.ServiceProvider.GetRequiredService<IConfiguration>();

        if (applyMigrations)
        {
            await context.Database.MigrateAsync();
        }

        // Single-tenant installs write hotel data under the compatibility tenant. The old
        // AddTenantDataIsolation migration used to create/backfill this row; migrations were
        // regenerated for PostgreSQL, so ensure it exists here before any tenant-owned seed
        // (rooms, settings) to avoid foreign-key failures on a fresh database.
        await SeedCompatTenantAsync(context);

        await SeedRolesAsync(roleManager);
        await SeedAdminUserAsync(userManager, configuration);
        await SeedRoomsAsync(context, configuration);
        await SeedSiteSettingsAsync(context);
        await LanguageSeedData.SeedLanguagesAndTranslationsAsync(context);
        await LanguageSeedData.SeedMissingTranslationsAsync(context);

        // Ortak özellik/olanak havuzu — sadece eksik öğeleri ekler (idempotent)
        await SeedFeaturePoolAsync(context);

        await SeedMissingSiteSettingsAsync(context);
        await SeedLookupItemsAsync(context);

        // Permission seed
        var permissionService = scope.ServiceProvider.GetRequiredService<IPermissionService>();
        await permissionService.SeedPermissionsAsync();

        // Geçmiş taşıma bayrağının tutarlılığını korur (artık no-op, eski entity'ler kaldırıldı)
        await MigrateToFeaturePoolAsync(context);
    }

    // =====================================================================
    // PER-TENANT VARSAYILAN SEED (idempotent)
    // Verilen context, hedef tenant'ın bağlamıyla açılmış olmalıdır; yazılan tenant-owned kayıtlar
    // (SiteSettings, Translation) o tenant'a damgalanır. Global katalog (Language/Feature/Permission)
    // ve Identity ayrıca (bir kez) seed edilir; burada yalnız otelin kendi varsayılanları oluşturulur.
    // =====================================================================
    // Ensures the single-tenant compatibility hotel (legacy-hotel) exists so tenant-owned writes have
    // a valid TenantId FK on a fresh database. Idempotent. Not used in multi-tenant hosting (tenants
    // are created via the platform console there).
    private static async Task SeedCompatTenantAsync(ApplicationDbContext context)
    {
        var id = Services.Tenancy.SingleTenantCompatibility.TenantId;
        if (await context.Tenants.AnyAsync(t => t.Id == id)) return;
        context.Tenants.Add(new Tenant
        {
            Id = id,
            Slug = "legacy-hotel",
            Name = "Mevcut otel",
            IsActive = true,
            TimeZoneId = "Europe/Istanbul"
        });
        await context.SaveChangesAsync();
    }

    public static async Task SeedTenantDefaultsAsync(ApplicationDbContext context)
    {
        if (!await context.SiteSettings.AnyAsync())
            await SeedSiteSettingsAsync(context);

        await SeedMissingSiteSettingsAsync(context);
        await LanguageSeedData.SeedLanguagesAndTranslationsAsync(context);
        await LanguageSeedData.SeedMissingTranslationsAsync(context);
        await SeedLookupItemsAsync(context);
    }


    // =====================================================================
    // ROLLER
    // =====================================================================
    private static async Task SeedRolesAsync(RoleManager<IdentityRole> roleManager)
    {
        string[] roles = { "Admin", "Manager", "Guest" };

        foreach (var role in roles)
        {
            if (!await roleManager.RoleExistsAsync(role))
                await roleManager.CreateAsync(new IdentityRole(role));
        }
    }


    // =====================================================================
    // ADMIN KULLANICI
    // =====================================================================
    private static async Task SeedAdminUserAsync(UserManager<ApplicationUser> userManager, IConfiguration configuration)
    {
        // White-label base projede sabit admin/manager hesabı otomatik oluşturulmaz.
        // Setup Wizard geldiğinde ilk admin kullanıcı oradan oluşturulacak.
        // Geliştirme ortamında geçici kullanıcı gerekiyorsa appsettings/User Secrets üzerinden
        // SeedAdmin:Enabled=true ve SeedAdmin:AdminEmail/AdminPassword değerleri verilebilir.
        if (!configuration.GetValue<bool>("SeedAdmin:Enabled"))
            return;

        var adminEmail = configuration["SeedAdmin:AdminEmail"];
        var adminPassword = configuration["SeedAdmin:AdminPassword"];

        if (string.IsNullOrWhiteSpace(adminEmail) || string.IsNullOrWhiteSpace(adminPassword))
            return;

        var existingAdmin = await userManager.FindByEmailAsync(adminEmail);
        if (existingAdmin == null)
        {
            var admin = new ApplicationUser
            {
                UserName = adminEmail,
                Email = adminEmail,
                FullName = configuration["SeedAdmin:AdminFullName"] ?? "Hotel Admin",
                EmailConfirmed = true
            };

            var adminResult = await userManager.CreateAsync(admin, adminPassword);
            if (adminResult.Succeeded)
                await userManager.AddToRoleAsync(admin, "Admin");
        }

        var managerEmail = configuration["SeedAdmin:ManagerEmail"];
        var managerPassword = configuration["SeedAdmin:ManagerPassword"];

        if (!string.IsNullOrWhiteSpace(managerEmail) && !string.IsNullOrWhiteSpace(managerPassword))
        {
            var existingManager = await userManager.FindByEmailAsync(managerEmail);
            if (existingManager == null)
            {
                var manager = new ApplicationUser
                {
                    UserName = managerEmail,
                    Email = managerEmail,
                    FullName = configuration["SeedAdmin:ManagerFullName"] ?? "Hotel Manager",
                    EmailConfirmed = true
                };

                var managerResult = await userManager.CreateAsync(manager, managerPassword);
                if (managerResult.Succeeded)
                    await userManager.AddToRoleAsync(manager, "Manager");
            }
        }
    }


    // =====================================================================
    // ODALAR (opsiyonel demo veri)
    // =====================================================================
    private static async Task SeedRoomsAsync(ApplicationDbContext context, IConfiguration configuration)
    {
        // White-label base projede oda/villa varsayılan olarak seed edilmez.
        // İlk oda Setup Wizard üzerinden oluşturulur. Demo veri gerekiyorsa
        // appsettings/User Secrets üzerinden SeedRooms:Enabled=true verilebilir.
        if (!configuration.GetValue<bool>("SeedRooms:Enabled")) return;
        if (await context.Rooms.AnyAsync()) return;

        var rooms = new List<Room>
        {
            new Room
            {
                RoomCode = "101",
                Name = "Family Room 101",
                Description = "Konforlu, ferah ve aile kullanımına uygun örnek oda.",
                Capacity = 5,
                BasePrice = 8000,
                IsActive = true
            },
            new Room
            {
                RoomCode = "102",
                Name = "Room 102",
                Description = "Kısa ve uzun konaklamalar için uygun, konforlu örnek oda.",
                Capacity = 3,
                BasePrice = 6500,
                IsActive = true
            },
            new Room
            {
                RoomCode = "103",
                Name = "Room 103",
                Description = "Modern tasarımlı, rahat ve işlevsel örnek oda.",
                Capacity = 3,
                BasePrice = 6500,
                IsActive = true
            }
        };

        await context.Rooms.AddRangeAsync(rooms);
        await context.SaveChangesAsync();
    }


    // =====================================================================
    // SITE SETTINGS — İLK KURULUM (tablo boşsa toplu eklenir)
    // =====================================================================
    private static async Task SeedSiteSettingsAsync(ApplicationDbContext context)
    {
        if (await context.SiteSettings.AnyAsync()) return;

        var settings = new List<SiteSetting>
        {
            new() { Key = "setup_completed", Value = "false", Description = "İlk kurulum tamamlandı mı?" },
            new() { Key = "about_image", Value = null, Description = "Hakkımızda bölümü tesis fotoğrafı" },
            new() { Key = "about_experience_years", Value = "2+", Description = "Deneyim yılı" },
            new() { Key = "about_guest_count", Value = "500+", Description = "Mutlu misafir sayısı" },
            new() { Key = "about_rating", Value = "4.8", Description = "Puan" },
            new() { Key = "payment_online_enabled", Value = "false", Description = "Online kredi kartı ödemesi aktif mi?" },
            new() { Key = "ical_sync_enabled", Value = "false", Description = "iCal senkronizasyonu (otomatik job + manuel buton) aktif mi?" },
            new() { Key = "ical_sync_interval_minutes", Value = "15", Description = "iCal otomatik senkronizasyon sıklığı (dakika)" },
            new() { Key = "reservation_timeout_creditcard_minutes", Value = "30", Description = "Kredi kartı ödeme süresi (dakika)" },
            new() { Key = "reservation_timeout_banktransfer_hours", Value = "2", Description = "Banka havalesi ödeme süresi (saat)" },
            new() { Key = "reservation_timeout_westernunion_hours", Value = "6", Description = "Western Union ödeme süresi (saat)" },
            new() { Key = "site_name", Value = "Hotel Management", Description = "Site / işletme adı" },
            new() { Key = "business_name", Value = "Hotel Management", Description = "İşletme adı" },
            new() { Key = "business_schema_type", Value = "Hotel", Description = "Schema.org işletme tipi" },
            new() { Key = "meta_description_tr", Value = "Konforlu odalar, kolay rezervasyon ve güvenilir konaklama deneyimi.", Description = "Varsayılan TR meta açıklama" },
            new() { Key = "meta_description_en", Value = "Comfortable rooms, easy booking and a reliable accommodation experience.", Description = "Varsayılan EN meta açıklama" },
            new() { Key = "meta_description_ar", Value = "غرف مريحة وحجز سهل وتجربة إقامة موثوقة.", Description = "Varsayılan AR meta açıklama" }
        };

        await context.SiteSettings.AddRangeAsync(settings);
        await context.SaveChangesAsync();
    }


    // =====================================================================
    // SITE SETTINGS — EKSİK ANAHTAR TAMAMLAMA (her zaman çalışır, sadece eksikleri ekler)
    // =====================================================================
    private static async Task SeedMissingSiteSettingsAsync(ApplicationDbContext context)
    {
        var existingKeys = (await context.SiteSettings
            .Select(s => s.Key)
            .ToListAsync())
            .ToHashSet();

        var obsoleteSettings = await context.SiteSettings
            .Where(s => s.Key == "module_excel_enabled")
            .ToListAsync();

        if (obsoleteSettings.Any())
        {
            context.SiteSettings.RemoveRange(obsoleteSettings);
            await context.SaveChangesAsync();
            existingKeys.Remove("module_excel_enabled");
        }

        var newSettings = new List<SiteSetting>();

        void AddIfMissing(string key, string? value, string description)
        {
            if (!existingKeys.Contains(key))
            {
                newSettings.Add(new SiteSetting { Key = key, Value = value, Description = description });
            }
        }

        // ── REZERVASYON / SENKRONİZASYON ─────────────────────────────
        AddIfMissing("reservation_timeout_creditcard_minutes", "30", "Kredi kartı ödeme süresi (dakika)");
        AddIfMissing("reservation_timeout_banktransfer_hours", "2", "Banka havalesi ödeme süresi (saat)");
        AddIfMissing("reservation_timeout_westernunion_hours", "6", "Western Union ödeme süresi (saat)");
        AddIfMissing("instagram_url", "", "Instagram profil linki (mail footer'ında gösterilir, boşsa gösterilmez)");
        AddIfMissing("whatsapp_number", "", "Otelin WhatsApp numarası (ülke kodu ile, sadece rakam — örn: 905551234567)");
        // iCal senkron limiti 16.11.2026'dan beri tek genel ayardır (IcalSyncWindow.SettingKey). Tohumlanmaz: eski otelde yoksa
        // eski kanal bazlı değerlerden türetilir, yeni otelde varsayılan 6 ay. Döviz kuru API anahtarı otel bazlı şifreli,
        // platform otel detayından girilir (docs/EXCHANGE_RATES_PLATFORM.md); otellere boş düz metin anahtar tohumlanmaz.
        AddIfMissing("booking_extranet_hotel_id", "", "Booking.com Extranet otel ID değeri (opsiyonel)");

        // ── WHITE-LABEL / KURULUM ──────────────────────────────────────
        AddIfMissing("setup_completed", "false", "İlk kurulum tamamlandı mı?");
        AddIfMissing("site_name", "Hotel Management", "Site / işletme adı");
        AddIfMissing("business_name", "Hotel Management", "İşletme adı");
        AddIfMissing("business_type", "Hotel", "İşletme tipi");
        AddIfMissing("default_currency", "TRY", "Ana para birimi");
        AddIfMissing("exchange_rates_enabled", "false", "Döviz gösterimi aktif mi?");
        AddIfMissing("guest_exchange_rates_enabled", "false", "Yaklaşık döviz gösterimi (isteğe bağlı)");
        AddIfMissing("module_ical_sync_enabled", "false", "iCal modülü aktif mi?");
        AddIfMissing("module_agency_enabled", "false", "Acente portalı aktif mi?");
        AddIfMissing("module_extra_services_enabled", "true", "Ek hizmetler aktif mi?");
        AddIfMissing("module_pdf_confirmation_enabled", "true", "PDF onay belgesi aktif mi?");
        AddIfMissing("seo_title_template", "{PageTitle} - {SiteName}", "SEO title şablonu");
        AddIfMissing("meta_description_tr", "Konforlu odalar, kolay rezervasyon ve güvenilir konaklama deneyimi.", "Varsayılan TR meta açıklama");
        AddIfMissing("meta_description_en", "Comfortable rooms, easy booking and a reliable accommodation experience.", "Varsayılan EN meta açıklama");
        AddIfMissing("meta_description_ar", "غرف مريحة وحجز سهل وتجربة إقامة موثوقة.", "Varsayılan AR meta açıklama");
        AddIfMissing("og_image_url", "", "Open Graph / sosyal paylaşım görseli");
        AddIfMissing("google_analytics_id", "", "Google Analytics ölçüm ID'si");
        AddIfMissing("business_schema_type", "Hotel", "Schema.org işletme tipi (Hotel/LodgingBusiness vb.)");
        AddIfMissing("contact_map_embed_url", "", "Google Maps embed URL");
        AddIfMissing("google_maps_embed_url", "", "Google Maps embed URL");
        AddIfMissing("contact_address", "", "İşletme adresi");
        AddIfMissing("contact_phone", "", "İşletme telefon numarası");
        AddIfMissing("contact_email", "", "İşletme e-posta adresi");
        AddIfMissing("logo_url", "", "Logo URL");
        AddIfMissing("favicon_url", "/favicon.ico", "Favicon URL");

        // ── TEMA AYARLARI ──────────────────────────────────────────────
        AddIfMissing("theme_color_primary", "#7C5C3E", "Ana renk (butonlar, linkler, vurgular)");
        AddIfMissing("theme_color_accent", "#C9A96E", "Vurgu rengi (arama ve rezervasyon düğmeleri, rozetler)");
        AddIfMissing("theme_color_bg", "#FAF7F2", "Sayfa arka plan rengi");
        AddIfMissing("theme_color_surface", "#FFFFFF", "Kart / panel yüzey rengi");
        AddIfMissing("theme_color_text", "#2C2411", "Ana metin rengi");
        AddIfMissing("theme_color_text_muted", "#7A6A55", "İkincil / soluk metin rengi");
        AddIfMissing("theme_color_border", "#E8DDD0", "Kenarlık rengi");
        AddIfMissing("theme_font_heading", "Playfair Display", "Başlık fontu (Google Fonts adı)");
        AddIfMissing("theme_font_body", "Inter", "Gövde fontu (Google Fonts adı)");
        AddIfMissing("theme_btn_radius", "4px", "Buton köşe yuvarlaklığı");
        AddIfMissing("theme_card_radius", "12px", "Kart köşe yuvarlaklığı");
        AddIfMissing("theme_mode", "light", "Tema modu: light / dark");
        // Tema kataloğu (docs/THEME_REDESIGN.md §6): eksik anahtarlar bugünkü görünümün karşılığıyla eklenir
        // (Heritage Klasik, yerleşim classic/slider/rail/list). ThemeResolver eksik anahtarda da aynı değeri kullanır.
        // theme_preset artık yazılmaz; eski kayıtlarda yalnız bilgi olarak okunur.
        AddIfMissing(ThemeCatalog.KeyThemeId, ThemeCatalog.DefaultId, "Misafir sitesi teması (ThemeCatalog kimliği)");
        AddIfMissing(ThemeCatalog.KeyLayoutHeader, ThemeCatalog.Default.Layout.Header, "Üst menü yerleşimi (classic/centered/minimal)");
        AddIfMissing(ThemeCatalog.KeyLayoutHero, ThemeCatalog.Default.Layout.Hero, "Ana sayfa hero yerleşimi (slider/split/compact)");
        AddIfMissing(ThemeCatalog.KeyLayoutHomeRooms, ThemeCatalog.Default.Layout.HomeRooms, "Ana sayfa oda yerleşimi (rail/grid/list)");
        AddIfMissing(ThemeCatalog.KeyLayoutRoomList, ThemeCatalog.Default.Layout.RoomList, "Oda listesi yerleşimi (list/grid)");

        // ── HERO GÖRSELİ ──────────────────────────────────────────────
        AddIfMissing("hero_image", "", "Hero section arka plan fotoğrafı");
        AddIfMissing("hero_overlay_opacity", "0.55", "Hero overlay karanlık katman yoğunluğu (0.0 - 1.0)");

        if (newSettings.Any())
        {
            await context.SiteSettings.AddRangeAsync(newSettings);
            await context.SaveChangesAsync();
        }
    }

    // =====================================================================
    // TANIM LİSTELERİ (Heritage 27.09.2026; 28.09.2026) — rezervasyon kaynağı / ödeme yöntemi
    // • Korumalı kodlar (LookupCodes.System, Protected) her çalışmada eksikse eklenir ve "sistem" işaretlenir.
    // • Diğer varsayılanlar (OTA'lar, Referans …) yalnız otelin İLK kurulumunda eklenir; panelden silinirse bir daha
    //   gelmez (bayrak: lookup_defaults_seeded). Tablo zaten doluysa ilk kurulum yapılmış sayılır.
    // Panelde değiştirilen ad ve sıraya dokunulmaz. SaaS: verilen context otelin bağlamıyla açılmış olmalı.
    // =====================================================================
    public const string LookupDefaultsSeededKey = "lookup_defaults_seeded";

    public static async Task SeedLookupItemsAsync(ApplicationDbContext context)
    {
        var rows = await context.LookupItems.ToListAsync();
        var flag = await context.SiteSettings.FirstOrDefaultAsync(s => s.Key == LookupDefaultsSeededKey);
        var firstRun = flag == null && rows.Count == 0;
        var existing = rows.Select(x => (x.Kind, x.Code)).ToHashSet();

        foreach (var row in rows)
        {
            var isProtected = LookupCodes.IsProtected(row.Kind, row.Code);
            if (row.IsSystem != isProtected) row.IsSystem = isProtected;
            if (isProtected && !row.IsActive) row.IsActive = true;
        }

        foreach (var d in LookupCodes.System)
        {
            if (existing.Contains((d.Kind, d.Code)) || (!d.Protected && !firstRun)) continue;
            context.LookupItems.Add(new LookupItem
            {
                Kind = d.Kind,
                Code = d.Code,
                NameTr = d.NameTr,
                IsSystem = d.Protected,
                IsActive = true,
                SortOrder = d.SortOrder
            });
        }

        if (flag == null)
            context.SiteSettings.Add(new SiteSetting { Key = LookupDefaultsSeededKey, Value = "1", Description = "Tanım listeleri varsayılanları eklendi (silinen OTA vb. geri eklenmez)" });

        if (context.ChangeTracker.HasChanges())
            await context.SaveChangesAsync();
    }


    // =====================================================================
    // ORTAK ÖZELLİK / OLANAK HAVUZU — VARSAYILAN VERİ
    // İkon bazlı idempotent kontrol: sadece eksik öğeleri ekler.
    // Atama (hangi öğe hangi odada) admin panelden elle yapılır,
    // bu metod sadece havuzu (katalogu) doldurur.
    // =====================================================================
    private static async Task SeedFeaturePoolAsync(ApplicationDbContext context)
    {
        var existingIcons = (await context.Features
            .Select(f => f.IconClass)
            .ToListAsync())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // (IconClass, Kind, [(LanguageCode, Name), ...])
        var defs = new (string Icon, FeatureKind Kind, (string Lang, string Name)[] Translations)[]
        {
            // ── OLANAKLAR (Kind = Amenity — adet anlamlı değil) ─────────
            ("bi bi-wifi", FeatureKind.Amenity, new[]
            {
                ("tr", "Ücretsiz Wi-Fi"),
                ("en", "Free Wi-Fi"),
                ("ar", "واي فاي مجاني")
            }),
            ("bi bi-cup-hot-fill", FeatureKind.Amenity, new[]
            {
                ("tr", "Kahvaltı Dahil"),
                ("en", "Breakfast Included"),
                ("ar", "شامل وجبة الإفطار")
            }),
            ("bi bi-car-front-fill", FeatureKind.Amenity, new[]
            {
                ("tr", "Ücretsiz Otopark"),
                ("en", "Free Parking"),
                ("ar", "موقف سيارات مجاني")
            }),
            ("bi bi-snow", FeatureKind.Amenity, new[]
            {
                ("tr", "Klima"),
                ("en", "Air Conditioning"),
                ("ar", "تكييف هواء")
            }),
            ("bi bi-tree-fill", FeatureKind.Amenity, new[]
            {
                ("tr", "Özel Bahçe"),
                ("en", "Private Garden"),
                ("ar", "حديقة خاصة")
            }),
            ("bi bi-tv-fill", FeatureKind.Amenity, new[]
            {
                ("tr", "Smart TV"),
                ("en", "Smart TV"),
                ("ar", "تلفزيون ذكي")
            }),
            ("bi bi-droplet-fill", FeatureKind.Amenity, new[]
            {
                ("tr", "Havuz (Ortak)"),
                ("en", "Shared Pool"),
                ("ar", "حمام سباحة مشترك")
            }),
            ("bi bi-egg-fried", FeatureKind.Amenity, new[]
            {
                ("tr", "Mini Mutfak"),
                ("en", "Kitchenette"),
                ("ar", "مطبخ صغير")
            }),
            ("bi bi-mountain", FeatureKind.Amenity, new[]
            {
                ("tr", "Dağ / Doğa Manzarası"),
                ("en", "Mountain / Nature View"),
                ("ar", "إطلالة على الجبل والطبيعة")
            }),
            ("bi bi-basket2-fill", FeatureKind.Amenity, new[]
            {
                ("tr", "Çamaşır Makinesi"),
                ("en", "Washing Machine"),
                ("ar", "غسالة ملابس")
            }),

            // ── ODA ÖZELLİKLERİ (Kind = Feature — adet anlamlı) ─────────
            ("bi bi-house-heart", FeatureKind.Feature, new[]
            {
                ("tr", "İki Kişilik Yatak"),
                ("en", "Double Bed"),
                ("ar", "سرير مزدوج")
            }),
            ("bi bi-moon-stars-fill", FeatureKind.Feature, new[]
            {
                ("tr", "Tek Kişilik Yatak"),
                ("en", "Single Bed"),
                ("ar", "سرير مفرد")
            }),
            ("bi bi-droplet-half", FeatureKind.Feature, new[]
            {
                ("tr", "Duşakabin"),
                ("en", "Shower Cabin"),
                ("ar", "كابينة دش")
            }),
            ("bi bi-wind", FeatureKind.Feature, new[]
            {
                ("tr", "Saç Kurutma Makinesi"),
                ("en", "Hair Dryer"),
                ("ar", "مجفف شعر")
            }),
            ("bi bi-door-open-fill", FeatureKind.Feature, new[]
            {
                ("tr", "Balkon / Teras"),
                ("en", "Balcony / Terrace"),
                ("ar", "شرفة / تراس")
            }),
        };

        bool added = false;

        foreach (var (icon, kind, translations) in defs)
        {
            if (existingIcons.Contains(icon)) continue;

            context.Features.Add(new Feature
            {
                IconClass = icon,
                Kind = kind,
                IsActive = true,
                Translations = translations.Select(t => new FeatureTranslation
                {
                    LanguageCode = t.Lang,
                    Name = t.Name
                }).ToList()
            });

            existingIcons.Add(icon);
            added = true;
        }

        if (added)
        {
            await context.SaveChangesAsync();
        }
    }


    // =====================================================================
    // FAZ 2 — GEÇMİŞ VERİ TAŞIMA BAYRAĞI (artık no-op)
    // Eski RoomAmenity / RoomFeatureTranslation entity'leri Faz 6'da kaldırıldı.
    // Bu metod yalnızca geçmişte set edilen "feature_pool_migrated" bayrağının
    // tutarlılığını korur; ileride tamamen silinebilir.
    // =====================================================================
    private static async Task MigrateToFeaturePoolAsync(ApplicationDbContext context)
    {
        var flag = await context.SiteSettings.FirstOrDefaultAsync(s => s.Key == "feature_pool_migrated");
        if (flag?.Value == "true") return;

        if (flag == null)
        {
            context.SiteSettings.Add(new SiteSetting
            {
                Key = "feature_pool_migrated",
                Value = "true",
                Description = "Faz 2 havuz veri taşıması tamamlandı (tek seferlik)."
            });
        }
        else
        {
            flag.Value = "true";
        }

        await context.SaveChangesAsync();
    }
}
