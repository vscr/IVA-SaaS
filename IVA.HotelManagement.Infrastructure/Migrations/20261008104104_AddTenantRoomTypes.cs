using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddTenantRoomTypes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "BedLayout",
                table: "RoomTranslations",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ViewDescription",
                table: "RoomTranslations",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MaxChildren",
                table: "Rooms",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "RoomTypeId",
                table: "Rooms",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "RoomTypes",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    SortOrder = table.Column<int>(type: "integer", nullable: false),
                    Capacity = table.Column<int>(type: "integer", nullable: false),
                    BaseGuestCount = table.Column<int>(type: "integer", nullable: false),
                    MaxChildren = table.Column<int>(type: "integer", nullable: false),
                    BasePrice = table.Column<decimal>(type: "numeric", nullable: false),
                    ExtraGuestPrice = table.Column<decimal>(type: "numeric", nullable: false),
                    AreaSqm = table.Column<int>(type: "integer", nullable: true),
                    BedLayout = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    ViewDescription = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    PriceIncludesBreakfast = table.Column<bool>(type: "boolean", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RoomTypes", x => x.Id);
                    table.UniqueConstraint("AK_RoomTypes_TenantId_Id", x => new { x.TenantId, x.Id });
                    table.ForeignKey(
                        name: "FK_RoomTypes_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "RoomTypeTranslations",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    RoomTypeId = table.Column<int>(type: "integer", nullable: false),
                    LanguageId = table.Column<int>(type: "integer", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    BedLayout = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    ViewDescription = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RoomTypeTranslations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_RoomTypeTranslations_Languages_LanguageId",
                        column: x => x.LanguageId,
                        principalTable: "Languages",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_RoomTypeTranslations_RoomTypes_TenantId_RoomTypeId",
                        columns: x => new { x.TenantId, x.RoomTypeId },
                        principalTable: "RoomTypes",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_RoomTypeTranslations_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Rooms_TenantId_RoomTypeId",
                table: "Rooms",
                columns: new[] { "TenantId", "RoomTypeId" });

            migrationBuilder.CreateIndex(
                name: "IX_RoomTypes_TenantId_Name",
                table: "RoomTypes",
                columns: new[] { "TenantId", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RoomTypeTranslations_LanguageId",
                table: "RoomTypeTranslations",
                column: "LanguageId");

            migrationBuilder.CreateIndex(
                name: "IX_RoomTypeTranslations_TenantId_RoomTypeId_LanguageId",
                table: "RoomTypeTranslations",
                columns: new[] { "TenantId", "RoomTypeId", "LanguageId" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Rooms_RoomTypes_TenantId_RoomTypeId",
                table: "Rooms",
                columns: new[] { "TenantId", "RoomTypeId" },
                principalTable: "RoomTypes",
                principalColumns: new[] { "TenantId", "Id" },
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Rooms_RoomTypes_TenantId_RoomTypeId",
                table: "Rooms");

            migrationBuilder.DropTable(
                name: "RoomTypeTranslations");

            migrationBuilder.DropTable(
                name: "RoomTypes");

            migrationBuilder.DropIndex(
                name: "IX_Rooms_TenantId_RoomTypeId",
                table: "Rooms");

            migrationBuilder.DropColumn(
                name: "BedLayout",
                table: "RoomTranslations");

            migrationBuilder.DropColumn(
                name: "ViewDescription",
                table: "RoomTranslations");

            migrationBuilder.DropColumn(
                name: "MaxChildren",
                table: "Rooms");

            migrationBuilder.DropColumn(
                name: "RoomTypeId",
                table: "Rooms");
        }
    }
}
