using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddChannexSoldRatePlans : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "SellOnChannels",
                table: "RatePlans",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "ChannelRoomTypeRatePlans",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ChannelRoomTypeId = table.Column<int>(type: "integer", nullable: false),
                    RatePlanId = table.Column<int>(type: "integer", nullable: false),
                    ExternalRatePlanId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Title = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    MealType = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    CreatePending = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    CreateBaselineJson = table.Column<string>(type: "text", nullable: true),
                    CreateSignature = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChannelRoomTypeRatePlans", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ChannelRoomTypeRatePlans_ChannelRoomTypes_TenantId_ChannelR~",
                        columns: x => new { x.TenantId, x.ChannelRoomTypeId },
                        principalTable: "ChannelRoomTypes",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ChannelRoomTypeRatePlans_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ChannelRoomTypeRatePlans_ExternalRatePlanId",
                table: "ChannelRoomTypeRatePlans",
                column: "ExternalRatePlanId");

            migrationBuilder.CreateIndex(
                name: "IX_ChannelRoomTypeRatePlans_TenantId_ChannelRoomTypeId_RatePla~",
                table: "ChannelRoomTypeRatePlans",
                columns: new[] { "TenantId", "ChannelRoomTypeId", "RatePlanId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ChannelRoomTypeRatePlans");

            migrationBuilder.DropColumn(
                name: "SellOnChannels",
                table: "RatePlans");
        }
    }
}
