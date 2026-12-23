using IVA.HotelManagement.Infrastructure.Data;
using IVA.HotelManagement.Core.Interfaces;
using IVA.HotelManagement.Web.Middleware;
using IVA.HotelManagement.Web.Services;
using IVA.HotelManagement.Web.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;

namespace IVA.HotelManagement.Web.Extensions;

public static class ApplicationBuilderExtensions
{
    public static IApplicationBuilder UseResponseCachePolicy(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            context.Response.OnStarting(() => { PublicAssetCache.Apply(context); return Task.CompletedTask; });
            await next();
        });

    public static WebApplication UseApplicationSecurityHeaders(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            var headers = context.Response.Headers;

            headers.TryAdd("X-Content-Type-Options", "nosniff");
            headers.TryAdd("X-Frame-Options", "SAMEORIGIN");
            headers.TryAdd("Referrer-Policy", "strict-origin-when-cross-origin");
            headers.TryAdd("Permissions-Policy", "camera=(), microphone=(), geolocation=()");
            headers.TryAdd("X-XSS-Protection", "0");

            await next();
        });

        return app;
    }

    // Sıra önemli: TLS proxy'de biter; UseHsts isteği X-Forwarded-Proto işlenmeden görürse "http" sanıp başlığı yazmaz.
    public static WebApplication UseForwardedHeadersAndTransportSecurity(this WebApplication app)
    {
        app.UseForwardedHeaders();
        if (!app.Environment.IsDevelopment())
        {
            app.UseExceptionHandler("/Home/Error");
            app.UseHsts();
        }
        // Hata işleyicinin içinde: reddedilen istek ona hiç ulaşmaz.
        app.UseMiddleware<ClientRequestErrorMiddleware>();

        return app;
    }

    public static WebApplication UseApplicationPipeline(this WebApplication app)
    {
        app.UseForwardedHeadersAndTransportSecurity();
        app.UseApplicationSecurityHeaders();
        app.UseResponseCachePolicy();
        app.UseHttpsRedirection();
        app.UseMiddleware<TenantHostMiddleware>();
        app.UseAuthentication();
        app.UseMiddleware<ChangeActorMiddleware>();
        app.UseMiddleware<TenantScopeMiddleware>();
        app.UseMiddleware<UploadRequestLimitMiddleware>();

        // Heritage: misafirin açtığı sayfada gövdesiz 4xx/5xx (ör. olmayan oda → NotFound()) boş beyaz sayfa
        // yerine otelin temasıyla hata sayfası. Yalnız GET/HEAD ve yönetim/API/platform/görsel/statik yollar
        // dışında: AJAX ve görsel yanıtlarının gövdesi değişmez. Yalnız otel alan adında (çözülmüş tenant): platform
        // ve bilinmeyen alan adı otel teması olmayan istekler, eskisi gibi gövdesiz kalır.
        app.UseWhen(
            ctx => (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method))
                   && !IsNonPagePath(ctx.Request.Path)
                   && ctx.RequestServices.GetService<ITenantContext>()?.IsResolved == true,
            branch =>
            {
                branch.UseStatusCodePagesWithReExecute("/Error/{0}");
                // Yeniden çalıştırmada yol /Error/404 olur, dil öneki kaybolur ve LanguageMiddleware dili TR'ye
                // çeker. İlk geçişte belirlenen dil burada saklanır (istisnada da).
                branch.Use(async (ctx, next) =>
                {
                    try { await next(); }
                    finally { ctx.Items.TryAdd("ErrorPageLang", ctx.Items["Lang"]); }
                });
            });

        var uploadsRoot = app.Services.GetRequiredService<PersistentStoragePaths>().UploadsPath;
        var multiTenant = app.Configuration.GetValue("Tenancy:EnableMultiTenantHosting", false);
        // Own this URL branch completely: a missing/forbidden file must never fall through to webroot/uploads.
        app.MapWhen(ctx => ctx.Request.Path.StartsWithSegments("/uploads", StringComparison.OrdinalIgnoreCase), branch =>
        {
            branch.Use(async (http, next) =>
            {
                var tenant = http.RequestServices.GetRequiredService<ITenantContext>();
                if (!AllowedMediaRequest(http.Request.Path.Value, uploadsRoot, tenant, multiTenant))
                { http.Response.StatusCode = StatusCodes.Status404NotFound; return; }
                await next();
            });
            branch.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new PhysicalFileProvider(uploadsRoot), RequestPath = "/uploads",
                OnPrepareResponse = ctx => PublicAssetCache.Mark(ctx.Context)
            });
            branch.Run(http => { http.Response.StatusCode = StatusCodes.Status404NotFound; return Task.CompletedTask; });
        });
        app.UseMiddleware<AdminManifestMiddleware>();
        app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = ctx => PublicAssetCache.Mark(ctx.Context) });

        // /tr eski adresleri de doğrudan 302 ile çöz; dil middleware'inin genel 301'inden önce.
        app.UseMiddleware<LegacyGuestLinkMiddleware>();
        app.UseMiddleware<LanguageMiddleware>();
        app.UseRouting();
        app.UseMiddleware<TenantEndpointBoundaryMiddleware>();
        app.UseRateLimiter();

        app.UseSession();

        app.UseAuthorization();

        app.UseMiddleware<SetupRedirectMiddleware>();

        return app;
    }

    private static bool IsNonPagePath(PathString path) =>
        new[] { "/api", "/Admin", "/panel-open", "/Platform", "/Setup", "/health", "/media", "/uploads", "/css", "/js", "/lib", "/images", "/Error" }
            .Any(prefix => path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase));

    private static bool AllowedMediaRequest(string? path, string root, ITenantContext tenant, bool multiTenant)
    {
        var segments = (path ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2 || !segments[0].Equals("uploads", StringComparison.OrdinalIgnoreCase)
            || segments.Skip(1).Any(s => s is "." or ".." || s.EndsWith('.')
                || s.IndexOfAny(['\\', ':', '\0', '%']) >= 0)) return false;
        if (segments[1].Equals("tenants", StringComparison.OrdinalIgnoreCase))
        {
            if (segments.Length < 4 || !tenant.IsResolved
                || !Guid.TryParseExact(segments[2], "N", out var requested)
                || requested != tenant.Tenant.Id) return false;
        }
        else if (multiTenant) return false;

        // Static file middleware follows filesystem links; apply the same reparse guard as uploads/deletes.
        try
        {
            var current = root;
            if (PersistentStoragePaths.IsLink(current)) return false;
            foreach (var segment in segments.Skip(1))
            {
                current = Path.Combine(current, segment);
                if (PersistentStoragePaths.IsLink(current)) return false;
            }
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    public static WebApplication MapApplicationRoutes(this WebApplication app)
    {
        // Attribute-routed controllers (ör. api/channex/webhook).
        app.MapControllers();

        app.MapControllerRoute(
            name: "admin",
            pattern: "Admin/{controller=Dashboard}/{action=Index}/{id?}",
            defaults: new { area = "" });

        app.MapControllerRoute(
            name: "default",
            pattern: "{controller=Home}/{action=Index}/{id?}");

        return app;
    }

    public static WebApplication MapHealthEndpoint(this WebApplication app)
    {
        app.MapGet("/health", async (ApplicationDbContext db, IWebHostEnvironment environment) =>
        {
            var dbAvailable = false;
            string? dbError = null;

            try
            {
                dbAvailable = await db.Database.CanConnectAsync();
            }
            catch (Exception ex)
            {
                // Public health responses must not expose connection/provider exception bodies.
                dbError = ex.GetType().Name;
            }

            var payload = new
            {
                status = dbAvailable ? "Healthy" : "Unhealthy",
                environment = environment.EnvironmentName,
                checks = new
                {
                    database = dbAvailable ? "Healthy" : "Unhealthy"
                },
                error = dbError
            };

            return dbAvailable
                ? Results.Ok(payload)
                : Results.Json(payload, statusCode: StatusCodes.Status503ServiceUnavailable);
        })
        .AllowAnonymous();

        return app;
    }

    public static async Task<WebApplication> RunDatabaseStartupTasksAsync(this WebApplication app)
    {
        var applyMigrations = app.Configuration.GetValue(
            "Database:ApplyMigrationsOnStartup",
            app.Environment.IsDevelopment());

        var seedData = app.Configuration.GetValue("Database:SeedDataOnStartup", true);
        // In multi-tenant hosting there is no request tenant at startup, so tenant-owned seeding cannot
        // run (and existing tenant data is filtered out of view). Global + first-tenant bootstrap is done
        // in single-tenant mode; multi-tenant startup assumes that bootstrap is complete.
        var multiTenantHosting = app.Configuration.GetValue("Tenancy:EnableMultiTenantHosting", false);
        var failStartupOnDatabaseError = app.Configuration.GetValue(
            "Database:FailStartupOnDatabaseError",
            applyMigrations);

        try
        {
            using var scope = app.Services.CreateScope();

            if (applyMigrations)
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                await db.Database.MigrateAsync();
            }

            if (seedData && !multiTenantHosting)
            {
                await DbSeeder.SeedAsync(scope.ServiceProvider, applyMigrations: false);
            }
            else if (seedData)
            {
                app.Logger.LogInformation(
                    "Çok otelli barındırma açık: başlangıç seed'i atlandı. Global ve ilk-otel verisi tek-otel modunda hazırlanmalıdır (bkz. TENANT_PILOT_RUNBOOK).");
            }

            // Yeni sürümle gelen arayüz çeviri anahtarları mevcut otellere de eklenir (seed bayrağından
            // bağımsız: bu veri değil, sürümün metnidir). Yalnız eksik anahtarlar eklenir; otelin düzenlediği
            // çeviriler ve ayarlar değişmez. Her otel kendi kapsamında ve iş kilidiyle çalışır; bir otelin
            // hatası diğerlerini durdurmaz. Kapatmak için Tenancy:SyncTranslationsOnStartup=false.
            if (multiTenantHosting && app.Configuration.GetValue("Tenancy:SyncTranslationsOnStartup", true))
            {
                await app.Services.GetRequiredService<IVA.HotelManagement.Infrastructure.Services.Tenancy.TenantJobDispatcher>()
                    .RunAsync("translation-sync", async (services, _) =>
                    {
                        var db = services.GetRequiredService<ApplicationDbContext>();
                        await LanguageSeedData.SeedMissingTranslationsAsync(db);
                        // Tanım listeleri (Heritage): korumalı kodlar her açılışta, varsayılanlar otelin ilk açılışında.
                        await DbSeeder.SeedLookupItemsAsync(db);
                    },
                        CancellationToken.None);
            }

            // Heritage LegacyPassportEncryption: rezervasyonlarda düz metin kalmış kimlik/pasaport numaraları otel otel
            // şifrelenir (idempotent). Hata açılışı durdurmaz; numara okunurken eski düz metin yine gösterilir.
            try
            {
                await app.Services.GetRequiredService<IVA.HotelManagement.Infrastructure.Services.Tenancy.TenantJobDispatcher>()
                    .RunAsync("identity-encryption", async (services, _) =>
                        await LegacyPassportEncryption.RunAsync(services.GetRequiredService<ApplicationDbContext>(),
                            services.GetRequiredService<ISensitiveDataProtector>(),
                            services.GetRequiredService<ILoggerFactory>().CreateLogger("LegacyPassportEncryption")),
                        CancellationToken.None);
            }
            catch (Exception ex)
            {
                app.Logger.LogError(ex, "Kimlik numarası şifreleme işi başarısız.");
            }
        }
        catch (Exception ex)
        {
            app.Logger.LogError(ex, "Database startup tasks failed.");

            if (failStartupOnDatabaseError)
            {
                throw;
            }
        }

        return app;
    }
}
