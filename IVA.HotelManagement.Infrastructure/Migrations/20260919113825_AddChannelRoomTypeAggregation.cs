using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddChannelRoomTypeAggregation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ChannelRoomTypes",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ChannelPropertyMappingId = table.Column<int>(type: "integer", nullable: false),
                    Code = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ExternalRoomTypeId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    ExternalRatePlanId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    RatePlanDisplayName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChannelRoomTypes", x => x.Id);
                    table.UniqueConstraint("AK_ChannelRoomTypes_TenantId_Id", x => new { x.TenantId, x.Id });
                    table.ForeignKey(
                        name: "FK_ChannelRoomTypes_ChannelPropertyMappings_TenantId_ChannelPr~",
                        columns: x => new { x.TenantId, x.ChannelPropertyMappingId },
                        principalTable: "ChannelPropertyMappings",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ChannelRoomTypes_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ChannelRoomTypeMembers",
                columns: table => new
                {
                    Id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    ChannelRoomTypeId = table.Column<int>(type: "integer", nullable: false),
                    RoomId = table.Column<int>(type: "integer", nullable: false),
                    IsActive = table.Column<bool>(type: "boolean", nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp without time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChannelRoomTypeMembers", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ChannelRoomTypeMembers_ChannelRoomTypes_TenantId_ChannelRoo~",
                        columns: x => new { x.TenantId, x.ChannelRoomTypeId },
                        principalTable: "ChannelRoomTypes",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ChannelRoomTypeMembers_Rooms_TenantId_RoomId",
                        columns: x => new { x.TenantId, x.RoomId },
                        principalTable: "Rooms",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_ChannelRoomTypeMembers_Tenants_TenantId",
                        column: x => x.TenantId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ChannelRoomTypeMembers_RoomId",
                table: "ChannelRoomTypeMembers",
                column: "RoomId");

            migrationBuilder.CreateIndex(
                name: "IX_ChannelRoomTypeMembers_TenantId_ChannelRoomTypeId_RoomId",
                table: "ChannelRoomTypeMembers",
                columns: new[] { "TenantId", "ChannelRoomTypeId", "RoomId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ChannelRoomTypeMembers_TenantId_RoomId",
                table: "ChannelRoomTypeMembers",
                columns: new[] { "TenantId", "RoomId" });

            migrationBuilder.CreateIndex(
                name: "IX_ChannelRoomTypes_TenantId_ChannelPropertyMappingId_Code",
                table: "ChannelRoomTypes",
                columns: new[] { "TenantId", "ChannelPropertyMappingId", "Code" },
                unique: true);

            // Backfill: convert each existing Channex (provider "channex-staging") 1:1 room mapping into a
            // size-1 ChannelRoomType + member, preserving the remote room-type/rate-plan UUIDs so content
            // sync PUT-updates rather than re-creating. Browser-import mappings (other providers) are left
            // untouched. Result: zero behaviour change for existing connections (a size-1 type == old 1:1).
            migrationBuilder.Sql(@"
INSERT INTO ""ChannelRoomTypes"" (""TenantId"",""ChannelPropertyMappingId"",""Code"",""Title"",""ExternalRoomTypeId"",""ExternalRatePlanId"",""RatePlanDisplayName"",""IsActive"",""CreatedAt"")
SELECT rm.""TenantId"", rm.""ChannelPropertyMappingId"",
       COALESCE(NULLIF(r.""RoomCode"", ''), rm.""Id""::text),
       COALESCE(NULLIF(r.""Name"", ''), NULLIF(r.""RoomCode"", ''), 'Oda'),
       rm.""ExternalRoomTypeId"",
       rp.""ExternalRatePlanId"",
       rp.""DisplayName"",
       rm.""IsActive"",
       (now() AT TIME ZONE 'UTC')
FROM ""ChannelRoomMappings"" rm
JOIN ""ChannelPropertyMappings"" pm ON pm.""TenantId"" = rm.""TenantId"" AND pm.""Id"" = rm.""ChannelPropertyMappingId""
JOIN ""ChannelConnections"" cc ON cc.""TenantId"" = pm.""TenantId"" AND cc.""Id"" = pm.""ChannelConnectionId""
LEFT JOIN ""Rooms"" r ON r.""TenantId"" = rm.""TenantId"" AND r.""Id"" = rm.""RoomId""
LEFT JOIN ""ChannelRatePlanMappings"" rp ON rp.""TenantId"" = rm.""TenantId"" AND rp.""ChannelRoomMappingId"" = rm.""Id"" AND rp.""LocalRatePlanCode"" = 'STANDARD'
WHERE cc.""ProviderCode"" = 'channex-staging';");

            migrationBuilder.Sql(@"
INSERT INTO ""ChannelRoomTypeMembers"" (""TenantId"",""ChannelRoomTypeId"",""RoomId"",""IsActive"",""CreatedAt"")
SELECT crt.""TenantId"", crt.""Id"", rm.""RoomId"", rm.""IsActive"", (now() AT TIME ZONE 'UTC')
FROM ""ChannelRoomTypes"" crt
JOIN ""ChannelRoomMappings"" rm ON rm.""TenantId"" = crt.""TenantId""
 AND rm.""ChannelPropertyMappingId"" = crt.""ChannelPropertyMappingId""
 AND rm.""ExternalRoomTypeId"" = crt.""ExternalRoomTypeId"";");

            migrationBuilder.Sql(@"
DELETE FROM ""ChannelRoomMappings"" rm
USING ""ChannelPropertyMappings"" pm, ""ChannelConnections"" cc
WHERE pm.""TenantId"" = rm.""TenantId"" AND pm.""Id"" = rm.""ChannelPropertyMappingId""
 AND cc.""TenantId"" = pm.""TenantId"" AND cc.""Id"" = pm.""ChannelConnectionId""
 AND cc.""ProviderCode"" = 'channex-staging';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ChannelRoomTypeMembers");

            migrationBuilder.DropTable(
                name: "ChannelRoomTypes");
        }
    }
}
