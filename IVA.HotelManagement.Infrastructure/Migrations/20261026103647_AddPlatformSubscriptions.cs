using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPlatformSubscriptions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "TenantSubscriptions",
                columns: table => new
                {
                    HotelId = table.Column<Guid>(type: "uuid", nullable: false),
                    PeriodStart = table.Column<DateOnly>(type: "date", nullable: false),
                    PeriodEnd = table.Column<DateOnly>(type: "date", nullable: false),
                    Fee = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    State = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp without time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TenantSubscriptions", x => x.HotelId);
                    table.CheckConstraint("CK_TenantSubscription_Fee", "\"Fee\" >= 0");
                    table.CheckConstraint("CK_TenantSubscription_Period", "\"PeriodEnd\" >= \"PeriodStart\"");
                    table.CheckConstraint("CK_TenantSubscription_Revision", "\"Revision\" > 0");
                    table.CheckConstraint("CK_TenantSubscription_State", "\"State\" IN ('Active', 'Suspended', 'Cancelled')");
                    table.ForeignKey(
                        name: "FK_TenantSubscriptions_Tenants_HotelId",
                        column: x => x.HotelId,
                        principalTable: "Tenants",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "TenantSubscriptionChanges",
                columns: table => new
                {
                    HotelId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<long>(type: "bigint", nullable: false),
                    ActorUserId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    ActorName = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                    ChangedAtUtc = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    BeforeJson = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    AfterJson = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TenantSubscriptionChanges", x => new { x.HotelId, x.Revision });
                    table.ForeignKey(
                        name: "FK_TenantSubscriptionChanges_TenantSubscriptions_HotelId",
                        column: x => x.HotelId,
                        principalTable: "TenantSubscriptions",
                        principalColumn: "HotelId",
                        onDelete: ReferentialAction.Restrict);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "TenantSubscriptionChanges");

            migrationBuilder.DropTable(
                name: "TenantSubscriptions");
        }
    }
}
