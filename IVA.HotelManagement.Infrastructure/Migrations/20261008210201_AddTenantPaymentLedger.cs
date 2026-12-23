using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddTenantPaymentLedger : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PaymentEntries",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ReservationId = table.Column<int>(type: "integer", nullable: false),
                    Date = table.Column<DateTime>(type: "date", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(18,2)", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    Method = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Note = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    CreatedBy = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    PaymentId = table.Column<int>(type: "integer", nullable: true),
                    ReversesEntryId = table.Column<int>(type: "integer", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PaymentEntries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PaymentEntries_Payments_TenantId_PaymentId",
                        columns: x => new { x.TenantId, x.PaymentId },
                        principalTable: "Payments",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PaymentEntries_Reservations_TenantId_ReservationId",
                        columns: x => new { x.TenantId, x.ReservationId },
                        principalTable: "Reservations",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PaymentEntries_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentEntries_TenantId_Date",
                table: "PaymentEntries",
                columns: new[] { "TenantId", "Date" });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentEntries_TenantId_PaymentId",
                table: "PaymentEntries",
                columns: new[] { "TenantId", "PaymentId" });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentEntries_TenantId_ReservationId",
                table: "PaymentEntries",
                columns: new[] { "TenantId", "ReservationId" });

            migrationBuilder.CreateIndex(
                name: "IX_PaymentEntries_TenantId_ReversesEntryId",
                table: "PaymentEntries",
                columns: new[] { "TenantId", "ReversesEntryId" },
                unique: true,
                filter: "\"ReversesEntryId\" IS NOT NULL");

            // Heritage: defterden önce alınmış tutar kaybolmasın. Ödenen tutarı olan her rezervasyona o tutarda tek
            // "Önceki kayıt" (Kind = 3, Opening) satırı; toplam kuruşu kuruşuna aynı kalır. Kart ödemelerinin ayrıntısı
            // Payments tablosunda durur. Yöntem rezervasyonun yöntemi, gün son güncelleme günü; tenant rezervasyonunki.
            migrationBuilder.Sql(@"
INSERT INTO ""PaymentEntries"" (""TenantId"", ""ReservationId"", ""Date"", ""Amount"", ""Kind"", ""Method"", ""Note"", ""CreatedBy"", ""PaymentId"", ""ReversesEntryId"", ""CreatedAt"", ""UpdatedAt"")
SELECT r.""TenantId"", r.""Id"",
       CAST(COALESCE(r.""UpdatedAt"", r.""CreatedAt"") AS date),
       r.""PaidAmount"",
       3,
       r.""PaymentMethod"",
       'Tahsilat defterinden önce kayıtlı ödenen tutar',
       'Sistem',
       NULL, NULL, (now() AT TIME ZONE 'utc'), NULL
FROM ""Reservations"" r
WHERE r.""PaidAmount"" <> 0
  AND NOT EXISTS (SELECT 1 FROM ""PaymentEntries"" e WHERE e.""TenantId"" = r.""TenantId"" AND e.""ReservationId"" = r.""Id"");");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PaymentEntries");
        }
    }
}
