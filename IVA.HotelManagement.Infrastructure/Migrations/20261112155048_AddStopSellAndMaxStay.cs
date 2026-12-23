using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddStopSellAndMaxStay : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "MaxNights",
                table: "StayRestrictions",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "StopSell",
                table: "StayDayClosures",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MaxNights",
                table: "StayRestrictions");

            migrationBuilder.DropColumn(
                name: "StopSell",
                table: "StayDayClosures");
        }
    }
}
