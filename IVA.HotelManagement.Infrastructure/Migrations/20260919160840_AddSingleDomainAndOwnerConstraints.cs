using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSingleDomainAndOwnerConstraints : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Enforces one domain and one Owner per tenant. If existing data already violates this,
            // creating the unique indexes below will FAIL by design — run the integrity pre-check first
            // (TenantCatalogService.FindIntegrityConflictsAsync or the SQL in TENANT_PLATFORM_ONBOARDING.md)
            // and fix conflicts by hand. Never applied here to the pilot/production database.
            migrationBuilder.DropIndex(
                name: "IX_TenantDomains_TenantId",
                table: "TenantDomains");

            migrationBuilder.CreateIndex(
                name: "IX_TenantMemberships_OneOwnerPerTenant",
                table: "TenantMemberships",
                column: "TenantId",
                unique: true,
                filter: "\"Role\" = 'Owner'");

            migrationBuilder.CreateIndex(
                name: "IX_TenantDomains_OneDomainPerTenant",
                table: "TenantDomains",
                column: "TenantId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TenantMemberships_OneOwnerPerTenant",
                table: "TenantMemberships");

            migrationBuilder.DropIndex(
                name: "IX_TenantDomains_OneDomainPerTenant",
                table: "TenantDomains");

            migrationBuilder.CreateIndex(
                name: "IX_TenantDomains_TenantId",
                table: "TenantDomains",
                column: "TenantId");
        }
    }
}
