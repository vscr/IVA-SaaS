using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPlatformModuleEntitlements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AllowedModulesJson",
                table: "Tenants",
                type: "text",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.AddColumn<string>(
                name: "PackageName",
                table: "Tenants",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            // Preserve the effective legacy flags once. Subsequent grants belong to the platform.
            migrationBuilder.Sql("""
                UPDATE "Tenants" AS t
                SET "AllowedModulesJson" = COALESCE((
                    SELECT json_agg(m.module ORDER BY m.module)::text
                    FROM (VALUES
                        ('ical_sync', 'module_ical_sync_enabled', false),
                        ('agency', 'module_agency_enabled', false),
                        ('extra_services', 'module_extra_services_enabled', true),
                        ('pdf_confirmation', 'module_pdf_confirmation_enabled', true),
                        ('online_payment', 'payment_online_enabled', false),
                        ('channel_browser_import', 'module_channel_browser_import_enabled', false),
                        ('channel_channex', 'module_channel_channex_enabled', false)
                    ) AS m(module, setting, default_enabled)
                    LEFT JOIN "SiteSettings" AS s ON s."TenantId" = t."Id" AND s."Key" = m.setting
                    WHERE CASE
                        WHEN s."Value" IS NULL OR s."Value" ~ '^\s*$' THEN m.default_enabled
                        ELSE lower(s."Value") IN ('true', '1', 'yes', 'on')
                    END
                ), '[]');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AllowedModulesJson",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "PackageName",
                table: "Tenants");
        }
    }
}
