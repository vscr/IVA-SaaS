using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddChannelStayRestrictions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ChannelStayRestrictions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ChannelRoomTypeId = table.Column<int>(type: "integer", nullable: false),
                    StartDate = table.Column<DateOnly>(type: "date", nullable: false),
                    EndDate = table.Column<DateOnly>(type: "date", nullable: false),
                    MinStayArrival = table.Column<int>(type: "integer", nullable: false),
                    ClosedToArrival = table.Column<bool>(type: "boolean", nullable: false),
                    ClosedToDeparture = table.Column<bool>(type: "boolean", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChannelStayRestrictions", x => x.Id);
                    table.CheckConstraint("CK_ChannelStayRestrictions_Dates", "\"EndDate\" >= \"StartDate\"");
                    table.CheckConstraint("CK_ChannelStayRestrictions_MinStay", "\"MinStayArrival\" >= 1");
                    table.ForeignKey(
                        name: "FK_ChannelStayRestrictions_ChannelRoomTypes_TenantId_ChannelRo~",
                        columns: x => new { x.TenantId, x.ChannelRoomTypeId },
                        principalTable: "ChannelRoomTypes",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ChannelStayRestrictions_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ChannelStayRestrictions_ChannelRoomTypeId_StartDate_EndDate",
                table: "ChannelStayRestrictions",
                columns: new[] { "ChannelRoomTypeId", "StartDate", "EndDate" });

            migrationBuilder.CreateIndex(
                name: "IX_ChannelStayRestrictions_TenantId_ChannelRoomTypeId",
                table: "ChannelStayRestrictions",
                columns: new[] { "TenantId", "ChannelRoomTypeId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ChannelStayRestrictions");
        }
    }
}
