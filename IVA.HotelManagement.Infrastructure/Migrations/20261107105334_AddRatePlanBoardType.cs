using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddRatePlanBoardType : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "BoardType",
                table: "Reservations",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "IncludesNote",
                table: "RatePlanTranslations",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "BoardType",
                table: "RatePlans",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "IncludesNote",
                table: "RatePlans",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BoardType",
                table: "Reservations");

            migrationBuilder.DropColumn(
                name: "IncludesNote",
                table: "RatePlanTranslations");

            migrationBuilder.DropColumn(
                name: "BoardType",
                table: "RatePlans");

            migrationBuilder.DropColumn(
                name: "IncludesNote",
                table: "RatePlans");
        }
    }
}
