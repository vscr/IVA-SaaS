using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddReservationImportOwner : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ImportOwner",
                table: "Reservations",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Reservations_TenantId_RoomId_ImportOwner_ExternalId",
                table: "Reservations",
                columns: new[] { "TenantId", "RoomId", "ImportOwner", "ExternalId" },
                unique: true,
                filter: "\"ImportOwner\" IS NOT NULL AND \"ExternalId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Reservations_TenantId_RoomId_ImportOwner_ExternalId",
                table: "Reservations");

            migrationBuilder.DropColumn(
                name: "ImportOwner",
                table: "Reservations");

        }
    }
}
