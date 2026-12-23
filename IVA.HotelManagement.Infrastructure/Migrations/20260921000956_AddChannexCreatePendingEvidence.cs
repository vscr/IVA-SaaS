using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddChannexCreatePendingEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "RatePlanCreateBaselineJson",
                table: "ChannelRoomTypes",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RatePlanCreateSignature",
                table: "ChannelRoomTypes",
                type: "character varying(400)",
                maxLength: 400,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RoomTypeCreateBaselineJson",
                table: "ChannelRoomTypes",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RoomTypeCreateSignature",
                table: "ChannelRoomTypes",
                type: "character varying(400)",
                maxLength: 400,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RatePlanCreateBaselineJson",
                table: "ChannelRoomTypes");

            migrationBuilder.DropColumn(
                name: "RatePlanCreateSignature",
                table: "ChannelRoomTypes");

            migrationBuilder.DropColumn(
                name: "RoomTypeCreateBaselineJson",
                table: "ChannelRoomTypes");

            migrationBuilder.DropColumn(
                name: "RoomTypeCreateSignature",
                table: "ChannelRoomTypes");
        }
    }
}
