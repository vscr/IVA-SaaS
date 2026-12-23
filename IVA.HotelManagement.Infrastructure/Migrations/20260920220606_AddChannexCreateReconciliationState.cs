using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddChannexCreateReconciliationState : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "RatePlanCreatePending",
                table: "ChannelRoomTypes",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "RoomTypeCreatePending",
                table: "ChannelRoomTypes",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RatePlanCreatePending",
                table: "ChannelRoomTypes");

            migrationBuilder.DropColumn(
                name: "RoomTypeCreatePending",
                table: "ChannelRoomTypes");
        }
    }
}
