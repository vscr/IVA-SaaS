using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPlatformChannexWebhookControl : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ChannexWebhookCallbackUrl",
                table: "Tenants",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ChannexWebhookEnabled",
                table: "Tenants",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "ChannexWebhookExternalId",
                table: "Tenants",
                type: "character varying(36)",
                maxLength: 36,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ChannexWebhookLastError",
                table: "Tenants",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ChannexWebhookPropertyId",
                table: "Tenants",
                type: "character varying(36)",
                maxLength: 36,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ChannexWebhookUpdatedAt",
                table: "Tenants",
                type: "timestamp without time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ChannexWebhookCallbackUrl",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "ChannexWebhookEnabled",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "ChannexWebhookExternalId",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "ChannexWebhookLastError",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "ChannexWebhookPropertyId",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "ChannexWebhookUpdatedAt",
                table: "Tenants");
        }
    }
}
