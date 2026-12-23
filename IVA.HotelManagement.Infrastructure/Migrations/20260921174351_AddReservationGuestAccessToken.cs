using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddReservationGuestAccessToken : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "GuestAccessToken",
                table: "Reservations",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            // Backfill so existing reservations also get a guest link secret. Website group bookings
            // (ExternalId 'GRP-…') share one token per tenant+group; every other reservation gets its own.
            // gen_random_uuid() uses PostgreSQL's cryptographically strong generator (built in since PG 13).
            // Old links without a token stop working by design; staff can re-share links from the admin panel.
            migrationBuilder.Sql("""
                UPDATE "Reservations" AS r
                SET "GuestAccessToken" = g."Token"
                FROM (
                    SELECT "TenantId", "ExternalId",
                           replace(gen_random_uuid()::text, '-', '') || replace(gen_random_uuid()::text, '-', '') AS "Token"
                    FROM "Reservations"
                    WHERE "ExternalId" LIKE 'GRP-%'
                    GROUP BY "TenantId", "ExternalId"
                ) AS g
                WHERE r."TenantId" = g."TenantId" AND r."ExternalId" = g."ExternalId";

                UPDATE "Reservations"
                SET "GuestAccessToken" = replace(gen_random_uuid()::text, '-', '') || replace(gen_random_uuid()::text, '-', '')
                WHERE "GuestAccessToken" IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "GuestAccessToken",
                table: "Reservations");
        }
    }
}
