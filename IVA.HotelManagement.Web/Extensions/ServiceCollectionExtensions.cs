using IVA.HotelManagement.Application.Services;
using IVA.HotelManagement.Core.Entities;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Core.Models;
using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Infrastructure.Repositories;
using IVA.HotelManagement.Infrastructure.Services;
using IVA.HotelManagement.Infrastructure.Services.Channels;
using IVA.HotelManagement.Infrastructure.Services.Tenancy;
using IVA.HotelManagement.Web.Tenancy;
using IVA.HotelManagement.Web.Filters;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Serilog;
using IVA.HotelManagement.Web.Services;
using System.Threading.RateLimiting;

namespace IVA.HotelManagement.Web.Extensions;

public static class ServiceCollectionExtensions
{
    public static WebApplicationBuilder ConfigureApplicationLogging(this WebApplicationBuilder builder)
    {
        var loggerConfiguration = new LoggerConfiguration()
            .MinimumLevel.Warning()
            .MinimumLevel.Override("IVA.HotelManagement.Application.Services.PaymentManagementService", Serilog.Events.LogEventLevel.Information)
            .MinimumLevel.Override("IVA.HotelManagement.Infrastructure.Services.IyzicoPaymentService", Serilog.Events.LogEventLevel.Information)
            .Enrich.FromLogContext();

        // The SQL Server log sink (Logging:UseSqlSink) was removed together with its Microsoft.Data.SqlClient ->
        // Azure.Identity -> Microsoft.Identity.Client dependency chain: it could never write to the PostgreSQL
        // database. Logs go to the console (collected by the host); the setting is ignored.
        OperationalLogFormatter.ConfigureConsole(loggerConfiguration, builder.Environment.IsProduction());

        Log.Logger = loggerConfiguration.CreateLogger();
        if (builder.Configuration.GetValue<bool>("Logging:UseSqlSink"))
            Log.Warning("Logging:UseSqlSink artık desteklenmiyor (PostgreSQL); ayar yok sayıldı, loglar konsola yazılıyor.");

        builder.Host.UseSerilog();
        OperationalLogHeartbeatService.Register(builder.Services, builder.Environment);
        return builder;
    }

    public static IServiceCollection AddDatabase(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<ApplicationDbContext>(options =>
            options.UseNpgsql(
                configuration.GetConnectionString("DefaultConnection"),
                npgsql =>
                {
                    npgsql.MigrationsAssembly("IVA.HotelManagement.Infrastructure");
                    // No retrying execution strategy: the app uses user-initiated transactions
                    // (Setup, payment callbacks, Channex) which a retrying strategy forbids.
                    // Matches the original SQL Server config (which had no retry).
                }));

        return services;
    }

    public static IServiceCollection AddApplicationIdentity(this IServiceCollection services)
    {
        services.AddIdentity<ApplicationUser, IdentityRole>(options =>
        {
            options.Password.RequireDigit = true;
            options.Password.RequireLowercase = true;
            options.Password.RequireUppercase = true;
            options.Password.RequireNonAlphanumeric = false;
            options.Password.RequiredLength = IVA.HotelManagement.Web.Security.PasswordPolicy.MinimumLength;
            options.User.RequireUniqueEmail = true;
            options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
            options.Lockout.MaxFailedAccessAttempts = 5;
        })
        .AddEntityFrameworkStores<ApplicationDbContext>()
        .AddDefaultTokenProviders();

        services.AddScoped<IUserStore<ApplicationUser>, IVA.HotelManagement.Web.Platform.ProtectedIdentityUserStore>();

        services.ConfigureApplicationCookie(options =>
        {
            // Hotel panel addresses; the platform host's challenges are moved to its /Platform/... pages below.
            options.LoginPath = IVA.HotelManagement.Web.Infrastructure.PanelAuthPaths.Login;
            options.LogoutPath = IVA.HotelManagement.Web.Infrastructure.PanelAuthPaths.Logout;
            options.AccessDeniedPath = IVA.HotelManagement.Web.Infrastructure.PanelAuthPaths.AccessDenied;
            var toLogin = options.Events.OnRedirectToLogin;
            var toAccessDenied = options.Events.OnRedirectToAccessDenied;
            options.Events.OnRedirectToLogin = context =>
            {
                context.RedirectUri = IVA.HotelManagement.Web.Infrastructure.PanelAuthPaths.ForHost(context.HttpContext, context.RedirectUri);
                return toLogin(context);
            };
            options.Events.OnRedirectToAccessDenied = context =>
            {
                context.RedirectUri = IVA.HotelManagement.Web.Infrastructure.PanelAuthPaths.ForHost(context.HttpContext, context.RedirectUri);
                return toAccessDenied(context);
            };
            options.Cookie.HttpOnly = true;
            options.ExpireTimeSpan = TimeSpan.FromHours(24);
        });

        return services;
    }

    public static IServiceCollection AddApplicationServices(this IServiceCollection services, IConfiguration configuration)
    {
        // Multi-tenant hosting stays gated behind TWO deliberate flags (pilot), so a single stray
        // EnableMultiTenantHosting still refuses to start. Both true only in an isolated pilot env.
        IVA.HotelManagement.Web.Tenancy.MultiTenantHostingGate.Ensure(
            configuration.GetValue("Tenancy:EnableMultiTenantHosting", false),
            configuration.GetValue("Tenancy:PilotConfirmed", false));
        services.AddTenantAuthentication(configuration);
        services.AddAgencyPortalAuthentication(configuration);
        services.AddScoped<TenantContext>(_ => configuration.GetValue("Tenancy:EnableMultiTenantHosting", false)
            ? new TenantContext() : SingleTenantCompatibility.CreateContext());
        services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
        services.AddScoped<TenantCatalogService>();
        // Otelin dışarıya verilen adresi platform kaydından (docs/TENANT_PLATFORM_ONBOARDING.md "Site adresi"); site_base_url ayarı okunmaz.
        services.AddScoped<IRequestOriginAccessor, IVA.HotelManagement.Web.Tenancy.HttpRequestOriginAccessor>();
        services.AddScoped<ITenantSiteAddress, TenantSiteAddress>();
        services.AddScoped<TenantSubscriptionService>();
        services.AddScoped<PlatformBillingService>();
        services.AddScoped<PlatformLeadService>();
        services.AddScoped<ReleaseCandidateService>();
        services.AddSingleton(IVA.HotelManagement.Web.Platform.ReleaseIdentity.FromAssembly(typeof(IVA.HotelManagement.Web.Controllers.PlatformController).Assembly));
        services.AddHostedService<IVA.HotelManagement.Web.Platform.PlatformLeadRetentionService>();
        services.Configure<IVA.HotelManagement.Web.Platform.PlatformLeadIntakeOptions>(configuration.GetSection(IVA.HotelManagement.Web.Platform.PlatformLeadIntakeOptions.Section));
        services.AddScoped<TenantOnboardingService>();
        services.AddScoped<TenantProvisioningService>();
        services.AddScoped<TenantAccessService>();
        services.AddScoped<TenantPersonnelService>();
        services.AddScoped<TenantPasswordRecovery>();
        services.AddScoped<TenantDeletionService>();
        services.Configure<TenantRecoveryOperatorOptions>(configuration.GetSection("RecoveryOperator"));
        services.AddScoped<TenantRecoveryOperator>();
        services.AddScoped<ITenantRecoveryOperatorAudit, TenantRecoveryOperatorAudit>();
        services.AddScoped<TenantResourceNames>();
        services.AddScoped<TenantMemoryCache>();
        services.AddScoped<TenantAvailabilityCache>();
        services.AddSingleton<TenantJobDispatcher>();
        services.AddScoped<ReservationExpiryJob>();
        services.AddScoped<IVA.HotelManagement.Infrastructure.Services.Notifications.NotificationDeliveryContext>();
        services.AddScoped<IVA.HotelManagement.Infrastructure.Services.Notifications.NotificationOutboxService>();
        services.AddScoped<IVA.HotelManagement.Infrastructure.Services.Notifications.NotificationOutboxProcessor>();
        services.AddHttpClient<ChannexStagingClient>(client => client.Timeout = TimeSpan.FromSeconds(20))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddScoped<ChannexStagingMappingService>();
        // Per-tenant integration secrets entered from the panel (encrypted in the DB) take precedence;
        // deployment configuration remains the fallback.
        services.AddScoped<IVA.HotelManagement.Web.Services.TenantIntegrationStore>();
        services.AddScoped<Microsoft.Extensions.Options.IOptions<ChannexOptions>>(sp =>
            Microsoft.Extensions.Options.Options.Create(
                sp.GetRequiredService<IVA.HotelManagement.Web.Services.TenantIntegrationStore>().ResolveChannexOptions(configuration, sp.GetRequiredService<ITenantContext>())));
        services.AddScoped<ChannexSyncService>();
        services.AddScoped<ChannexBookingService>();
        services.AddScoped<ChannexRuntime>();
        services.AddScoped<IChannexRuntimeGuard, ChannexRuntimeGuard>();
        services.AddScoped<ChannexWebhookRemoteService>();
        services.AddScoped<IVA.HotelManagement.Web.Services.ChannexActivationService>();
        services.AddScoped<IVA.HotelManagement.Web.Services.ChannelSourceService>();
        services.AddScoped<IVA.HotelManagement.Web.Services.TenantPaymentCredentialService>();
        services.AddScoped<IVA.HotelManagement.Web.Services.TenantDemoNoticeService>();
        services.AddScoped<IVA.HotelManagement.Web.Services.TenantVisionKeyService>();
        services.AddSingleton<ChannexWebhookQueue>();
        services.AddHostedService<ChannexWebhookWorker>();
        services.AddHostedService<ChannexWorker>();
        services.AddScoped<ChannexInventoryCache>();
        services.AddScoped<ChannexReadbackDetailsCache>();
        services.AddScoped<IRoomRepository, RoomRepository>();
        services.AddScoped<IRoomService, RoomService>();
        services.AddScoped<RoomFormService>();
        services.AddScoped<IRoomTypeService, RoomTypeService>();
        services.AddScoped<IPageService, PageService>();
        services.AddScoped<ContactMessageService>();
        services.AddScoped<IContactMessageService>(sp => sp.GetRequiredService<ContactMessageService>());
        services.AddScoped<IContactMessageNotifier>(sp => sp.GetRequiredService<ContactMessageService>());
        services.AddScoped<ICancellationPolicyService, CancellationPolicyService>();
        services.AddScoped<IRatePlanService, RatePlanService>();
        services.AddScoped<IStayRuleService, StayRuleService>();
        services.AddScoped<IReservationRepository, ReservationRepository>();
        services.AddScoped<IReservationService, ReservationService>();
        services.AddScoped<IReservationHistoryService, ReservationHistoryService>();
        services.AddScoped<ReservationTrackingService>();
        services.AddScoped<IReservationTrackingService>(sp => sp.GetRequiredService<ReservationTrackingService>());
        services.AddScoped<IGuestCancellationNotifier>(sp => sp.GetRequiredService<ReservationTrackingService>());
        services.AddScoped<IChannexOutageNotifier, ChannexOutageNotifier>();
        services.AddScoped<IDashboardService, DashboardService>();
        services.AddScoped<IGuestProfileService, GuestProfileService>();
        services.AddScoped<ICashReportService, CashReportService>();
        services.AddScoped<ISensitiveDataProtector, IVA.HotelManagement.Infrastructure.Services.TenantSensitiveDataProtector>();
        services.AddScoped<IReservationGuestService, ReservationGuestService>();
        services.AddScoped<IKbsSettingsStore, IVA.HotelManagement.Infrastructure.Services.TenantKbsSettingsStore>();
        services.AddScoped<IKbsIntegrationService, KbsIntegrationService>();
        // Pasaport/kimlik okuma (docs/PASSPORT_OCR_VISION.md): otelin anahtarı scoped okunur; platform hesabının istemcisi tektir.
        services.AddSingleton<IVA.HotelManagement.Infrastructure.Services.PlatformVisionClient>();
        services.AddScoped<IVA.HotelManagement.Infrastructure.Services.TenantVisionKeyStore>();
        services.AddHttpClient<IVA.HotelManagement.Infrastructure.Services.IGoogleVisionApi, IVA.HotelManagement.Infrastructure.Services.GoogleVisionRestApi>(client =>
        {
            client.BaseAddress = IVA.HotelManagement.Infrastructure.Services.GoogleVisionRestApi.BaseAddress;
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("IVA-PMS/1.0");
        });
        services.AddScoped<IPassportOcrService, IVA.HotelManagement.Infrastructure.Services.PassportOcrService>();
        services.AddHttpClient<IKbsSoapClient, IVA.HotelManagement.Infrastructure.Services.KbsSoapClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("IVA-KBS/1.0");
        });
        services.AddScoped<IDashboardApprovalService, DashboardApprovalService>();
        services.AddScoped<IRoomCalendarBulkService, RoomCalendarBulkService>();
        services.AddScoped<ITranslationCoverageService, TranslationCoverageService>();
        services.AddScoped<IExpenseRepository, ExpenseRepository>();
        services.AddScoped<IExpenseService, ExpenseService>();
        services.AddScoped<IExpenseCategoryService, ExpenseCategoryService>();
        services.AddScoped<ILookupService, LookupService>();
        services.AddScoped<IReportService, ReportService>();
        services.AddScoped<IRoomPricingRepository, RoomPricingRepository>();
        services.AddScoped<IRoomPricingService, RoomPricingService>();
        services.AddScoped<PriceCheckService>();   // Fiyatlar "Fiyatı dene" (yazmaz)
        services.AddScoped<IVA.HotelManagement.Web.Services.PricesPageBuilder>();   // Fiyatlar sayfasının modeli (yazmaz)
        services.AddScoped<IFileUploadService>(sp =>
        {
            var env = sp.GetRequiredService<IWebHostEnvironment>();
            return new FileUploadService(env.WebRootPath, sp.GetRequiredService<ITenantContext>(),
                allowLegacyDeletion: !configuration.GetValue("Tenancy:EnableMultiTenantHosting", false),
                uploadsRootPath: sp.GetRequiredService<IVA.HotelManagement.Web.Services.PersistentStoragePaths>().UploadsPath);
        });
        services.AddScoped<IRoomImageService, RoomImageService>();
        services.AddScoped<ISiteSettingService, SiteSettingService>();
        services.AddScoped<IModuleService, ModuleService>();
        services.AddScoped<ICalendarService, CalendarService>();
        services.AddScoped<IEmailService, EmailService>();
        services.AddScoped<IMailConfigurationService, MailConfigurationService>();
        services.AddSingleton<GuestExchangeRateCache>();
        // Döviz kuru anahtarı otel bazlı şifreli; yalnız platform otel detayından girer (docs/EXCHANGE_RATES_PLATFORM.md).
        // Misafir yolu kendi 1 sn sınırını koyar; saatlik işçi ve "Bağlantıyı test et" daha uzun bekler.
        services.AddScoped<IVA.HotelManagement.Infrastructure.Services.TenantExchangeRateKeyStore>();
        services.AddScoped<ITenantExchangeRateKey>(sp => sp.GetRequiredService<IVA.HotelManagement.Infrastructure.Services.TenantExchangeRateKeyStore>());
        services.AddScoped<IVA.HotelManagement.Web.Services.TenantExchangeRateKeyService>();
        services.AddHostedService<IVA.HotelManagement.Web.Services.ExchangeRateRefreshWorker>();
        services.AddHttpClient(GuestExchangeRateCache.ClientName, client => client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();
        // Yeni rezervasyon / grup / durum e-postaları istekte gönderilmez, otelin outbox'ına yazılır (QueuedReservationNotificationService);
        // outbox teslimatı ve diğer bildirimler asıl bildiriciyi (ReservationNotificationService) kullanır.
        services.AddScoped<ReservationNotificationService>();
        services.AddScoped<IReservationNotificationService, QueuedReservationNotificationService>();
        services.AddScoped<IBlockedDateService, BlockedDateService>();
        services.AddScoped<IFeatureCatalogService, FeatureCatalogService>();
        services.AddScoped<IRoomFeatureAssignmentService, RoomFeatureAssignmentService>();
        services.AddScoped<IAppLogService, AppLogService>();
        services.AddScoped<IVA.HotelManagement.Web.Services.ChannexConnectedSites>();
        services.AddScoped<IVA.HotelManagement.Web.Services.ChannelSupportService>();
        services.AddScoped<IChannelSupportNotifier>(sp => sp.GetRequiredService<IVA.HotelManagement.Web.Services.ChannelSupportService>());
        services.AddScoped<IVA.HotelManagement.Web.Services.ChannelSupportOverview>();
        services.AddScoped<IVA.HotelManagement.Web.Infrastructure.ChannelSupportAuditFilter>();
        services.AddScoped<IReservationPdfService, ReservationPdfService>();
        services.AddScoped<IReservationExcelExportService, ReservationExcelExportService>();
        services.AddScoped<ILanguageService, LanguageService>();
        services.AddScoped<ITranslationService, TranslationService>();
        services.AddScoped<ITranslator, Translator>();
        services.AddScoped<IPermissionService, PermissionService>();
        services.AddScoped<IExtraServiceService, ExtraServiceService>();
        services.AddScoped<IAgencyService, AgencyService>();

        services.AddScoped<Microsoft.Extensions.Options.IOptions<SmtpSettings>>(sp => Microsoft.Extensions.Options.Options.Create(TenantIntegrationOptions.Read<SmtpSettings>(configuration, sp.GetRequiredService<ITenantContext>(), "SmtpSettings")));
        services.AddScoped<Microsoft.Extensions.Options.IOptions<IyzicoSettings>>(sp => Microsoft.Extensions.Options.Options.Create(sp.GetRequiredService<IVA.HotelManagement.Web.Services.TenantIntegrationStore>().ResolveIyzicoOptions(configuration, sp.GetRequiredService<ITenantContext>())));
        services.AddScoped<Microsoft.Extensions.Options.IOptions<PaymentSettings>>(sp => Microsoft.Extensions.Options.Options.Create(
            sp.GetRequiredService<IVA.HotelManagement.Web.Services.TenantIntegrationStore>().ResolvePaymentOptions(configuration, sp.GetRequiredService<ITenantContext>())));

        services.AddScoped<Microsoft.Extensions.Options.IOptions<NestPaySettings>>(sp => Microsoft.Extensions.Options.Options.Create(
            sp.GetRequiredService<IVA.HotelManagement.Web.Services.TenantIntegrationStore>().ResolveNestPayOptions(configuration, sp.GetRequiredService<ITenantContext>())));
        services.AddSingleton<IVA.HotelManagement.Infrastructure.Services.NestPay.NestPayBankCatalog>();
        services.AddHttpClient(IVA.HotelManagement.Infrastructure.Services.NestPay.NestPayApiClient.ClientName,
            client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        services.AddSingleton<IVA.HotelManagement.Infrastructure.Services.NestPay.INestPayStatusQuery, IVA.HotelManagement.Infrastructure.Services.NestPay.NestPayApiClient>();
        services.AddScoped<IVA.HotelManagement.Infrastructure.Services.NestPay.NestPayPaymentService>();
        services.AddScoped<IyzicoPaymentService>();
        services.AddScoped<IPaymentServiceFactory, PaymentServiceFactory>();
        services.AddScoped<IPaymentManagementService, PaymentManagementService>();
        services.AddScoped<IOnlinePaymentAvailability, OnlinePaymentAvailability>();
        services.AddScoped<IVA.HotelManagement.Web.Services.PublishReadinessService>();
        services.AddScoped<IVA.HotelManagement.Web.Services.ThemeResolver>();
        services.AddSingleton<IIyzicoCredentialVerifier, IyzicoCredentialVerifier>();
        services.AddScoped<IPaymentCredentialArchive>(sp => sp.GetRequiredService<IVA.HotelManagement.Web.Services.TenantIntegrationStore>());
        // Otelin sanal POS seçimi (payment_provider; yalnız platform yazar). Yoksa Payment:ActiveProvider, o da yoksa iyzico.
        services.AddScoped<IPaymentProviderSelection>(sp => sp.GetRequiredService<IVA.HotelManagement.Web.Services.TenantIntegrationStore>());
        services.AddScoped<IPaymentLedgerService, PaymentLedgerService>();

        services.AddHostedService<CheckInReminderService>();
        services.AddScoped<IVA.HotelManagement.Infrastructure.Services.GoogleSheets.TenantGoogleSheetsCredentialStore>();
        services.AddScoped<IVA.HotelManagement.Infrastructure.Services.GoogleSheets.GoogleSheetsSyncService>();
        services.AddScoped<IVA.HotelManagement.Infrastructure.Services.GoogleSheets.IGoogleSheetsTokenSource,
            IVA.HotelManagement.Infrastructure.Services.GoogleSheets.GoogleSheetsTokenSource>();
        services.AddHttpClient<IVA.HotelManagement.Infrastructure.Services.GoogleSheets.IGoogleSheetsClient,
            IVA.HotelManagement.Infrastructure.Services.GoogleSheets.GoogleSheetsClient>(client => client.Timeout = TimeSpan.FromSeconds(30))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();
        services.AddHostedService<IVA.HotelManagement.Infrastructure.Services.GoogleSheets.GoogleSheetsSyncWorker>();
        services.AddScoped<ICalSyncService>();
        services.AddHttpClient("ICalFeeds", client => client.Timeout = TimeSpan.FromSeconds(30));
        services.AddHostedService<ICalWorker>();
        services.AddHostedService<ReservationExpiryService>();
        services.AddHostedService<IVA.HotelManagement.Infrastructure.Services.Notifications.NotificationOutboxWorker>();

        return services;
    }

    public static IServiceCollection AddWebInfrastructure(this IServiceCollection services)
    {
        services.AddMemoryCache();
        services.AddDistributedMemoryCache();
        services.AddSession(options =>
        {
            options.IdleTimeout = TimeSpan.FromDays(30);
            options.Cookie.HttpOnly = true;
            options.Cookie.IsEssential = true;
            options.Cookie.Name = ".HotelManagement.AgencySession";
        });

        services.AddHttpContextAccessor();
        services.AddScoped<SiteSettingsFilter>();

        services.AddSingleton<Microsoft.AspNetCore.Mvc.DataAnnotations.IValidationAttributeAdapterProvider, TurkishValidationAttributeAdapterProvider>();
        services.AddControllersWithViews(options =>
        {
            options.ModelBinderProviders.Insert(0, new DecimalFormBindingProvider());
            var messages = options.ModelBindingMessageProvider;
            messages.SetAttemptedValueIsInvalidAccessor((_, _) => "Geçerli bir değer girin.");
            messages.SetUnknownValueIsInvalidAccessor(_ => "Geçerli bir değer girin.");
            messages.SetValueIsInvalidAccessor(_ => "Geçerli bir değer girin.");
            messages.SetValueMustBeANumberAccessor(_ => "Geçerli bir sayı girin.");
            messages.SetValueMustNotBeNullAccessor(_ => "Bu alan zorunludur.");
            messages.SetMissingBindRequiredValueAccessor(_ => "Bu alan zorunludur.");
            messages.SetMissingKeyOrValueAccessor(() => "Bu alan zorunludur.");
            options.Filters.Add<SiteSettingsFilter>();
            options.Filters.Add<TenantSubscriptionFilter>();
            options.Filters.Add<AdminFlashSectionFilter>();
        });

        // CMS sayfaları kök adreste: controller adları sayfa adresi olamaz (PageSlug, PageSlugRouteConstraint).
        PageSlugRouteConstraint.ReserveControllerNames();
        services.Configure<RouteOptions>(options =>
            options.ConstraintMap[PageSlugRouteConstraint.Name] = typeof(PageSlugRouteConstraint));

        return services;
    }

    public static IServiceCollection AddForwardedHeaderSupport(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = 1;
            if (!configuration.GetValue("Tenancy:EnableMultiTenantHosting", false))
            {
                options.KnownIPNetworks.Clear();
                options.KnownProxies.Clear();
            }
            else
            {
                // nginx is the single trusted hop; never trust CF headers directly in Kestrel.
                options.KnownIPNetworks.Clear();
                options.KnownProxies.Clear();
                options.KnownProxies.Add(System.Net.IPAddress.Loopback);
                options.KnownProxies.Add(System.Net.IPAddress.IPv6Loopback);
                foreach (var value in configuration.GetSection("Tenancy:KnownProxies").Get<string[]>() ?? [])
                {
                    if (!System.Net.IPAddress.TryParse(value, out var address))
                        throw new InvalidOperationException("Tenancy:KnownProxies geçerli IP adresleri içermelidir.");
                    options.KnownProxies.Add(address);
                }
            }
        });

        return services;
    }

    public static IServiceCollection AddApplicationRateLimiting(this IServiceCollection services)
    {
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = 429;

            options.AddPolicy("agencyLoginByIp", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions { Window = TimeSpan.FromMinutes(1), PermitLimit = 10, QueueLimit = 0 }));

            options.AddPolicy("loginByIp", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        Window = TimeSpan.FromMinutes(1),
                        PermitLimit = 10,
                        QueueLimit = 0
                    }));

            options.AddPolicy("passwordRecoveryByIp", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions { Window = TimeSpan.FromMinutes(15), PermitLimit = 5, QueueLimit = 0 }));
            options.AddPolicy("passwordResetByIp", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions { Window = TimeSpan.FromMinutes(1), PermitLimit = 10, QueueLimit = 0 }));

            options.AddPolicy("setupByIp", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        Window = TimeSpan.FromMinutes(5),
                        PermitLimit = 10,
                        QueueLimit = 0
                    }));

            options.AddPolicy("availabilityByIp", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        Window = TimeSpan.FromMinutes(1),
                        PermitLimit = 30,
                        QueueLimit = 0
                    }));

            options.AddPolicy("reservationCheckByIp", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        Window = TimeSpan.FromMinutes(1),
                        PermitLimit = 60,
                        QueueLimit = 0
                    }));

            options.AddPolicy("reservationCreateByIp", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        Window = TimeSpan.FromMinutes(1),
                        PermitLimit = 5,
                        QueueLimit = 0
                    }));

            // Misafir takip sorgusu (Heritage reservationLookupByIp): rezervasyon no + e-posta/telefon tahminine karşı
            // IP başına 5 dakikada 10.
            options.AddPolicy("reservationLookupByIp", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        Window = TimeSpan.FromMinutes(5),
                        PermitLimit = 10,
                        QueueLimit = 0
                    }));

            // Ödeme özeti ve sağlayıcı oturumu (Heritage paymentByIp): IP başına dakikada 6.
            options.AddPolicy("paymentByIp", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        Window = TimeSpan.FromMinutes(1),
                        PermitLimit = 6,
                        QueueLimit = 0
                    }));

            // İletişim formu: spam ve e-posta kötüye kullanımına karşı IP başına 10 dakikada 5 mesaj.
            options.AddPolicy("contactByIp", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        Window = TimeSpan.FromMinutes(10),
                        PermitLimit = 5,
                        QueueLimit = 0
                    }));

            // Tanıtım sitesinin potansiyel müşteri gönderimi: token geçerli olsa da dakikalık ortak kota.
            options.AddPolicy(IVA.HotelManagement.Web.Platform.PlatformLeadIntake.RateLimitPolicy,
                IVA.HotelManagement.Web.Platform.PlatformLeadIntake.Partition);

            options.AddPolicy("channexWebhookByIp", httpContext =>
                RateLimitPartition.GetFixedWindowLimiter(
                    partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                    factory: _ => new FixedWindowRateLimiterOptions
                    {
                        Window = TimeSpan.FromMinutes(1),
                        PermitLimit = 120,
                        QueueLimit = 0
                    }));

            options.OnRejected = async (context, cancellationToken) =>
            {
                context.HttpContext.Response.StatusCode = 429;
                context.HttpContext.Response.ContentType = "application/json";
                await context.HttpContext.Response.WriteAsync(
                    "{\"success\":false,\"error\":\"Cok fazla istek gonderildi. Lutfen bir dakika bekleyip tekrar deneyin.\"}",
                    cancellationToken);
            };
        });

        return services;
    }
}
