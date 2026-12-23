using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddTenantReservationCancellationRequest : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CancellationRequestMessage",
                table: "Reservations",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CancellationRequestedAt",
                table: "Reservations",
                type: "timestamp without time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CancellationRequestMessage",
                table: "Reservations");

            migrationBuilder.DropColumn(
                name: "CancellationRequestedAt",
                table: "Reservations");
        }
    }
}
