using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddProviderBookingBinding : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "HandoverStartedAt",
                table: "ChannelImportPolicies",
                type: "timestamp without time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PreviousAuthority",
                table: "ChannelImportPolicies",
                type: "character varying(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StateBeforePause",
                table: "ChannelImportPolicies",
                type: "character varying(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TargetAuthority",
                table: "ChannelImportPolicies",
                type: "character varying(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.AddUniqueConstraint(
                name: "AK_BlockedDates_TenantId_Id",
                table: "BlockedDates",
                columns: new[] { "TenantId", "Id" });

            migrationBuilder.CreateTable(
                name: "ProviderBookingBindings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    Channel = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    Provider = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ProviderBookingId = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    ReservationId = table.Column<int>(type: "integer", nullable: true),
                    BlockedDateId = table.Column<int>(type: "integer", nullable: true),
                    EvidenceNote = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    VerifiedRoomId = table.Column<int>(type: "integer", nullable: false),
                    VerifiedStartDate = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    VerifiedEndDate = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    VerifiedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    VerifiedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    VerifiedGeneration = table.Column<long>(type: "bigint", nullable: false),
                    TransferredGeneration = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProviderBookingBindings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ProviderBookingBindings_BlockedDates_TenantId_BlockedDateId",
                        columns: x => new { x.TenantId, x.BlockedDateId },
                        principalTable: "BlockedDates",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ProviderBookingBindings_Reservations_TenantId_ReservationId",
                        columns: x => new { x.TenantId, x.ReservationId },
                        principalTable: "Reservations",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ProviderBookingBindings_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProviderBookingBindings_TenantId_BlockedDateId",
                table: "ProviderBookingBindings",
                columns: new[] { "TenantId", "BlockedDateId" });

            migrationBuilder.CreateIndex(
                name: "IX_ProviderBookingBindings_TenantId_Channel_BlockedDateId",
                table: "ProviderBookingBindings",
                columns: new[] { "TenantId", "Channel", "BlockedDateId" });

            migrationBuilder.CreateIndex(
                name: "IX_ProviderBookingBindings_TenantId_Channel_Provider_ProviderB~",
                table: "ProviderBookingBindings",
                columns: new[] { "TenantId", "Channel", "Provider", "ProviderBookingId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ProviderBookingBindings_TenantId_Channel_ReservationId",
                table: "ProviderBookingBindings",
                columns: new[] { "TenantId", "Channel", "ReservationId" });

            migrationBuilder.CreateIndex(
                name: "IX_ProviderBookingBindings_TenantId_ReservationId",
                table: "ProviderBookingBindings",
                columns: new[] { "TenantId", "ReservationId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProviderBookingBindings");

            migrationBuilder.DropColumn(
                name: "HandoverStartedAt",
                table: "ChannelImportPolicies");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_BlockedDates_TenantId_Id",
                table: "BlockedDates");

            migrationBuilder.DropColumn(
                name: "PreviousAuthority",
                table: "ChannelImportPolicies");

            migrationBuilder.DropColumn(
                name: "StateBeforePause",
                table: "ChannelImportPolicies");

            migrationBuilder.DropColumn(
                name: "TargetAuthority",
                table: "ChannelImportPolicies");
        }
    }
}
