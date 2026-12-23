using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AdjustReservationHistoryDeleteSemantics : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_PaymentRefunds_Reservations_TenantId_ReservationId",
                table: "PaymentRefunds");

            migrationBuilder.DropForeignKey(
                name: "FK_ReservationChanges_Reservations_TenantId_ReservationId",
                table: "ReservationChanges");

            migrationBuilder.AddForeignKey(
                name: "FK_PaymentRefunds_Reservations_TenantId_ReservationId",
                table: "PaymentRefunds",
                columns: new[] { "TenantId", "ReservationId" },
                principalTable: "Reservations",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_ReservationChanges_Reservations_TenantId_ReservationId",
                table: "ReservationChanges",
                columns: new[] { "TenantId", "ReservationId" },
                principalTable: "Reservations",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_PaymentRefunds_Reservations_TenantId_ReservationId",
                table: "PaymentRefunds");

            migrationBuilder.DropForeignKey(
                name: "FK_ReservationChanges_Reservations_TenantId_ReservationId",
                table: "ReservationChanges");

            migrationBuilder.AddForeignKey(
                name: "FK_PaymentRefunds_Reservations_TenantId_ReservationId",
                table: "PaymentRefunds",
                columns: new[] { "TenantId", "ReservationId" },
                principalTable: "Reservations",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_ReservationChanges_Reservations_TenantId_ReservationId",
                table: "ReservationChanges",
                columns: new[] { "TenantId", "ReservationId" },
                principalTable: "Reservations",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);
        }
    }
}
