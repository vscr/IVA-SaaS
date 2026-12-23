using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddChannexDurableInboxReplay : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "HeldForAuthority",
                table: "ChannelBookingRevisions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "OtaChannel",
                table: "ChannelBookingRevisions",
                type: "character varying(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ChannelBookingRevisions_ChannelConnectionId_OtaChannel_Proc~",
                table: "ChannelBookingRevisions",
                columns: new[] { "ChannelConnectionId", "OtaChannel", "ProcessedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ChannelBookingRevisions_ChannelConnectionId_OtaChannel_Proc~",
                table: "ChannelBookingRevisions");

            migrationBuilder.DropColumn(
                name: "HeldForAuthority",
                table: "ChannelBookingRevisions");

            migrationBuilder.DropColumn(
                name: "OtaChannel",
                table: "ChannelBookingRevisions");
        }
    }
}
