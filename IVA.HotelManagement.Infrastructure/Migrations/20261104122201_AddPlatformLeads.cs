using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPlatformLeads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PlatformLeads",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    HotelName = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    Email = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: false),
                    Phone = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    RoomCount = table.Column<int>(type: "integer", nullable: true),
                    Message = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    Consent = table.Column<bool>(type: "boolean", nullable: false),
                    ConsentTextVersion = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    SourcePage = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    SubmittedAtUtc = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    ReceivedAtUtc = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Notes = table.Column<string>(type: "character varying(8000)", maxLength: 8000, nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    UpdatedBy = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    IdempotencyKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    ContentHash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlatformLeads", x => x.Id);
                    table.CheckConstraint("CK_PlatformLead_Consent", "\"Consent\"");
                    table.CheckConstraint("CK_PlatformLead_RoomCount", "\"RoomCount\" IS NULL OR (\"RoomCount\" BETWEEN 1 AND 10000)");
                    table.CheckConstraint("CK_PlatformLead_Status", "\"Status\" IN ('New', 'Contacted', 'Closed', 'Invalid')");
                });

            migrationBuilder.CreateIndex(
                name: "IX_PlatformLeads_ContentHash_ReceivedAtUtc",
                table: "PlatformLeads",
                columns: new[] { "ContentHash", "ReceivedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_PlatformLeads_IdempotencyKey",
                table: "PlatformLeads",
                column: "IdempotencyKey",
                unique: true,
                filter: "\"IdempotencyKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PlatformLeads_ReceivedAtUtc",
                table: "PlatformLeads",
                column: "ReceivedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_PlatformLeads_Status_ReceivedAtUtc",
                table: "PlatformLeads",
                columns: new[] { "Status", "ReceivedAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PlatformLeads");
        }
    }
}
