using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RemoveChannelImportAuthority : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // One source per hotel: an active Channex wins, and the holds of the old authority flow no longer apply.
            migrationBuilder.Sql("""
                UPDATE "SiteSettings" s SET "Value" = 'false'
                FROM "Tenants" t
                WHERE s."TenantId" = t."Id" AND t."ChannexWebhookEnabled" AND s."Key" = 'ical_sync_enabled';

                UPDATE "ChannelSyncIssues" SET "IsResolved" = TRUE, "ResolvedAt" = (now() AT TIME ZONE 'utc')
                WHERE "IssueType" = 'authority_hold' AND NOT "IsResolved";

                UPDATE "ICalSyncIssues" SET "IsResolved" = TRUE
                WHERE "Source" LIKE '% authority' AND NOT "IsResolved";
                """);

            migrationBuilder.DropTable(
                name: "ChannelImportPolicies");

            migrationBuilder.DropTable(
                name: "ProviderBookingBindings");

            migrationBuilder.DropUniqueConstraint(
                name: "AK_BlockedDates_TenantId_Id",
                table: "BlockedDates");

            migrationBuilder.DropColumn(
                name: "HeldForAuthority",
                table: "ChannelBookingRevisions");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "HeldForAuthority",
                table: "ChannelBookingRevisions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddUniqueConstraint(
                name: "AK_BlockedDates_TenantId_Id",
                table: "BlockedDates",
                columns: new[] { "TenantId", "Id" });

            migrationBuilder.CreateTable(
                name: "ChannelImportPolicies",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Authority = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    Channel = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ChannexChannelId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    ChannexEnvironment = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    ChannexPropertyId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    CoveredRoomIds = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    Generation = table.Column<long>(type: "bigint", nullable: false),
                    HandoverStartedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    InventoryNote = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    PreviousAuthority = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    ReviewedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    ReviewedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    State = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    StateBeforePause = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    TargetAuthority = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChannelImportPolicies", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ChannelImportPolicies_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ProviderBookingBindings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    BlockedDateId = table.Column<int>(type: "integer", nullable: true),
                    Channel = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    EvidenceNote = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    Provider = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ProviderBookingId = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    ReservationId = table.Column<int>(type: "integer", nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    TransferredGeneration = table.Column<long>(type: "bigint", nullable: true),
                    VerifiedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    VerifiedBy = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    VerifiedEndDate = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    VerifiedGeneration = table.Column<long>(type: "bigint", nullable: false),
                    VerifiedRoomId = table.Column<int>(type: "integer", nullable: false),
                    VerifiedStartDate = table.Column<DateTime>(type: "timestamp without time zone", nullable: false)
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
                name: "IX_ChannelImportPolicies_TenantId_Channel",
                table: "ChannelImportPolicies",
                columns: new[] { "TenantId", "Channel" },
                unique: true);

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
    }
}
