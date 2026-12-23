using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPrimaryDomain : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsPrimary",
                table: "TenantDomains",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // Backfill: pick one domain per hotel as primary (prefer verified, then alphabetical).
            migrationBuilder.Sql(@"
                UPDATE ""TenantDomains"" SET ""IsPrimary"" = true
                WHERE ""Id"" IN (
                    SELECT DISTINCT ON (""TenantId"") ""Id""
                    FROM ""TenantDomains""
                    ORDER BY ""TenantId"", (""VerifiedAt"" IS NULL), ""Host""
                );");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IsPrimary",
                table: "TenantDomains");
        }
    }
}
