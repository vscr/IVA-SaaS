using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddTenantCancellationPolicies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CancellationPolicyName",
                table: "Reservations",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CancellationPolicyText",
                table: "Reservations",
                type: "character varying(1500)",
                maxLength: 1500,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "FreeCancellationUntil",
                table: "Reservations",
                type: "timestamp without time zone",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "PrepaymentAmount",
                table: "Reservations",
                type: "numeric(18,2)",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<int>(
                name: "PrepaymentNights",
                table: "Reservations",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "CancellationPolicies",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    StartDate = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    EndDate = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    FreeCancellationDays = table.Column<int>(type: "integer", nullable: false),
                    PrepaymentNights = table.Column<int>(type: "integer", nullable: false),
                    Note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    SortOrder = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CancellationPolicies", x => x.Id);
                    table.UniqueConstraint("AK_CancellationPolicies_TenantId_Id", x => new { x.TenantId, x.Id });
                    table.ForeignKey(
                        name: "FK_CancellationPolicies_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CancellationPolicyTranslations",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    CancellationPolicyId = table.Column<int>(type: "integer", nullable: false),
                    LanguageId = table.Column<int>(type: "integer", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CancellationPolicyTranslations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CancellationPolicyTranslations_CancellationPolicies_TenantI~",
                        columns: x => new { x.TenantId, x.CancellationPolicyId },
                        principalTable: "CancellationPolicies",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_CancellationPolicyTranslations_Languages_LanguageId",
                        column: x => x.LanguageId,
                        principalTable: "Languages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_CancellationPolicyTranslations_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CancellationPolicies_TenantId_IsActive_StartDate",
                table: "CancellationPolicies",
                columns: new[] { "TenantId", "IsActive", "StartDate" });

            migrationBuilder.CreateIndex(
                name: "IX_CancellationPolicyTranslations_LanguageId",
                table: "CancellationPolicyTranslations",
                column: "LanguageId");

            migrationBuilder.CreateIndex(
                name: "IX_CancellationPolicyTranslations_TenantId_CancellationPolicyI~",
                table: "CancellationPolicyTranslations",
                columns: new[] { "TenantId", "CancellationPolicyId", "LanguageId" },
                unique: true);

            // Eski site ayarlarını Heritage koşul ayarlarına taşı (her otel için, yeni anahtar yoksa):
            // free_cancellation_hours (saat) → cancellation_default_free_days (gün, yukarı yuvarlanır);
            // cancellation_policy (serbest metin) → cancellation_policy_note (tüm koşullara eklenen not, 500 karakter).
            // Eski satırlar silinmez (geri dönüşte okunabilsin); kod artık onları okumaz.
            migrationBuilder.Sql("""
                INSERT INTO "SiteSettings" ("TenantId", "Key", "Value", "Description", "UpdatedAt")
                SELECT s."TenantId", 'cancellation_default_free_days',
                       CAST(LEAST(CEIL(CAST(s."Value" AS numeric) / 24), 365) AS integer)::text,
                       'Varsayılan ücretsiz iptal (gün)', (now() AT TIME ZONE 'utc')
                FROM "SiteSettings" s
                WHERE s."Key" = 'free_cancellation_hours' AND s."Value" ~ '^[0-9]{1,5}$'
                  AND NOT EXISTS (SELECT 1 FROM "SiteSettings" x
                                  WHERE x."TenantId" = s."TenantId" AND x."Key" = 'cancellation_default_free_days');

                INSERT INTO "SiteSettings" ("TenantId", "Key", "Value", "Description", "UpdatedAt")
                SELECT s."TenantId", 'cancellation_policy_note', LEFT(BTRIM(s."Value"), 500),
                       'İptal koşullarına eklenen not', (now() AT TIME ZONE 'utc')
                FROM "SiteSettings" s
                WHERE s."Key" = 'cancellation_policy' AND COALESCE(BTRIM(s."Value"), '') <> ''
                  AND NOT EXISTS (SELECT 1 FROM "SiteSettings" x
                                  WHERE x."TenantId" = s."TenantId" AND x."Key" = 'cancellation_policy_note');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CancellationPolicyTranslations");

            migrationBuilder.DropTable(
                name: "CancellationPolicies");

            migrationBuilder.DropColumn(
                name: "CancellationPolicyName",
                table: "Reservations");

            migrationBuilder.DropColumn(
                name: "CancellationPolicyText",
                table: "Reservations");

            migrationBuilder.DropColumn(
                name: "FreeCancellationUntil",
                table: "Reservations");

            migrationBuilder.DropColumn(
                name: "PrepaymentAmount",
                table: "Reservations");

            migrationBuilder.DropColumn(
                name: "PrepaymentNights",
                table: "Reservations");
        }
    }
}
