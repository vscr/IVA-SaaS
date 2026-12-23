using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddTenantReservationGuests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ReservationGuests",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ReservationId = table.Column<int>(type: "integer", nullable: false),
                    FirstName = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    LastName = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    DocumentType = table.Column<int>(type: "integer", nullable: false),
                    DocumentNumberEncrypted = table.Column<string>(type: "text", nullable: false),
                    DocumentFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    DocumentLastFour = table.Column<string>(type: "character varying(4)", maxLength: 4, nullable: false),
                    CountryCode = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    BirthDate = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    Phone = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    VehiclePlate = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    KbsStatus = table.Column<int>(type: "integer", nullable: false),
                    KbsEntryAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    KbsExitAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    KbsLastErrorCode = table.Column<int>(type: "integer", nullable: true),
                    KbsLastMessage = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReservationGuests", x => x.Id);
                    table.UniqueConstraint("AK_ReservationGuests_TenantId_Id", x => new { x.TenantId, x.Id });
                    table.ForeignKey(
                        name: "FK_ReservationGuests_Reservations_TenantId_ReservationId",
                        columns: x => new { x.TenantId, x.ReservationId },
                        principalTable: "Reservations",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ReservationGuests_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "KbsNotificationLogs",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ReservationGuestId = table.Column<int>(type: "integer", nullable: false),
                    Operation = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Success = table.Column<bool>(type: "boolean", nullable: false),
                    ErrorCode = table.Column<int>(type: "integer", nullable: true),
                    Message = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    CompletedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_KbsNotificationLogs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_KbsNotificationLogs_ReservationGuests_TenantId_ReservationG~",
                        columns: x => new { x.TenantId, x.ReservationGuestId },
                        principalTable: "ReservationGuests",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_KbsNotificationLogs_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_KbsNotificationLogs_ReservationGuestId_CreatedAt",
                table: "KbsNotificationLogs",
                columns: new[] { "ReservationGuestId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_KbsNotificationLogs_TenantId_ReservationGuestId",
                table: "KbsNotificationLogs",
                columns: new[] { "TenantId", "ReservationGuestId" });

            migrationBuilder.CreateIndex(
                name: "IX_ReservationGuests_TenantId_ReservationId_DocumentFingerprint",
                table: "ReservationGuests",
                columns: new[] { "TenantId", "ReservationId", "DocumentFingerprint" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "KbsNotificationLogs");

            migrationBuilder.DropTable(
                name: "ReservationGuests");
        }
    }
}
