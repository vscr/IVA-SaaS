using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddTenantLookupItems : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "LookupItems",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    Code = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    NameTr = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    IsSystem = table.Column<bool>(type: "boolean", nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    SortOrder = table.Column<int>(type: "integer", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LookupItems", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LookupItems_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_LookupItems_TenantId_Kind_Code",
                table: "LookupItems",
                columns: new[] { "TenantId", "Kind", "Code" },
                unique: true);

            // Heritage tanım listeleri: mevcut her otele varsayılan kaynak (Kind 1) ve ödeme yöntemi (Kind 2) tanımları ve
            // "ilk kurulum yapıldı" bayrağı (DbSeeder.SeedLookupItemsAsync ile aynı küme; silinen OTA bir daha eklenmez).
            // Kodlar enum zamanında da metin olarak saklanıyordu; rezervasyon ve tahsilat satırları değişmez.
            migrationBuilder.Sql(@"
INSERT INTO ""LookupItems"" (""TenantId"", ""Kind"", ""Code"", ""NameTr"", ""IsSystem"", ""IsActive"", ""SortOrder"", ""CreatedAt"", ""UpdatedAt"")
SELECT t.""Id"", d.kind, d.code, d.name, d.is_system, TRUE, d.sort_order, (now() AT TIME ZONE 'utc'), NULL
FROM ""Tenants"" t
CROSS JOIN (VALUES
    (1, 'Direct', 'Direkt', TRUE, 10),
    (1, 'Booking', 'Booking.com', FALSE, 20),
    (1, 'Airbnb', 'Airbnb', FALSE, 30),
    (1, 'Hotels', 'Hotels.com', FALSE, 40),
    (1, 'Agency', 'Acente', TRUE, 50),
    (1, 'Referral', 'Referans', FALSE, 60),
    (1, 'Other', 'Diğer', TRUE, 1000),
    (2, 'Cash', 'Nakit', TRUE, 10),
    (2, 'BankTransfer', 'Banka Havalesi', TRUE, 20),
    (2, 'CreditCard', 'Kredi Kartı', TRUE, 30),
    (2, 'WesternUnion', 'Western Union', TRUE, 40),
    (2, 'BookingPayment', 'Booking.com Ödeme', FALSE, 50),
    (2, 'AirbnbPayment', 'Airbnb Ödeme', FALSE, 60),
    (2, 'HotelsPayment', 'Hotels.com Ödeme', FALSE, 70),
    (2, 'Other', 'Diğer', TRUE, 1000)
) AS d(kind, code, name, is_system, sort_order);

INSERT INTO ""SiteSettings"" (""TenantId"", ""Key"", ""Value"", ""Description"", ""UpdatedAt"")
SELECT t.""Id"", 'lookup_defaults_seeded', '1', 'Tanım listeleri varsayılanları eklendi (silinen OTA vb. geri eklenmez)', (now() AT TIME ZONE 'utc')
FROM ""Tenants"" t
WHERE NOT EXISTS (SELECT 1 FROM ""SiteSettings"" s WHERE s.""TenantId"" = t.""Id"" AND s.""Key"" = 'lookup_defaults_seeded');");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"DELETE FROM ""SiteSettings"" WHERE ""Key"" = 'lookup_defaults_seeded';");
            migrationBuilder.DropTable(
                name: "LookupItems");
        }
    }
}
