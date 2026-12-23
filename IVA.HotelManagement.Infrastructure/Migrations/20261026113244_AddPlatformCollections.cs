using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPlatformCollections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PlatformCollections",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    HotelId = table.Column<Guid>(type: "uuid", nullable: false),
                    OperationId = table.Column<Guid>(type: "uuid", nullable: false),
                    SubscriptionRevision = table.Column<long>(type: "bigint", nullable: false),
                    OccurredOn = table.Column<DateOnly>(type: "date", nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    Method = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    ReversalOfId = table.Column<Guid>(type: "uuid", nullable: true),
                    ActorUserId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    ActorName = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp without time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlatformCollections", x => x.Id);
                    table.UniqueConstraint("AK_PlatformCollections_HotelId_Id", x => new { x.HotelId, x.Id });
                    table.CheckConstraint("CK_PlatformCollection_Amount", "(\"ReversalOfId\" IS NULL AND \"Amount\" > 0) OR (\"ReversalOfId\" IS NOT NULL AND \"Amount\" < 0 AND \"ReversalOfId\" <> \"Id\")");
                    table.CheckConstraint("CK_PlatformCollection_Currency", "\"Currency\" = 'TRY'");
                    table.CheckConstraint("CK_PlatformCollection_Method", "\"Method\" IN ('BankTransfer', 'Cash', 'Card', 'Other')");
                    table.CheckConstraint("CK_PlatformCollection_Operation", "\"OperationId\" <> '00000000-0000-0000-0000-000000000000'::uuid");
                    table.ForeignKey(
                        name: "FK_PlatformCollections_PlatformCollections_HotelId_ReversalOfId",
                        columns: x => new { x.HotelId, x.ReversalOfId },
                        principalTable: "PlatformCollections",
                        principalColumns: new[] { "HotelId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PlatformCollections_TenantSubscriptionChanges_HotelId_Subsc~",
                        columns: x => new { x.HotelId, x.SubscriptionRevision },
                        principalTable: "TenantSubscriptionChanges",
                        principalColumns: new[] { "HotelId", "Revision" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PlatformCollections_Tenants_HotelId",
                        column: x => x.HotelId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PlatformCollections_HotelId_CreatedAtUtc_Id",
                table: "PlatformCollections",
                columns: new[] { "HotelId", "CreatedAtUtc", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_PlatformCollections_HotelId_OperationId",
                table: "PlatformCollections",
                columns: new[] { "HotelId", "OperationId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PlatformCollections_HotelId_ReversalOfId",
                table: "PlatformCollections",
                columns: new[] { "HotelId", "ReversalOfId" },
                unique: true,
                filter: "\"ReversalOfId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PlatformCollections_HotelId_SubscriptionRevision",
                table: "PlatformCollections",
                columns: new[] { "HotelId", "SubscriptionRevision" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PlatformCollections");
        }
    }
}
