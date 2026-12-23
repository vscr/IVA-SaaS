using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IVA.HotelManagement.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddReleaseCandidates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ReleaseCandidates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CommitSha = table.Column<string>(type: "character(40)", fixedLength: true, maxLength: 40, nullable: false),
                    CommitMessage = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    CommittedAtUtc = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    ChangedFileCount = table.Column<int>(type: "integer", nullable: false),
                    ChangedFiles = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    TestsPassed = table.Column<int>(type: "integer", nullable: false),
                    TestsTotal = table.Column<int>(type: "integer", nullable: false),
                    HasNewMigrations = table.Column<bool>(type: "boolean", nullable: false),
                    MigrationNames = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false),
                    MigrationCount = table.Column<int>(type: "integer", nullable: false),
                    LastMigration = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true),
                    ArtifactName = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    GitHubRunId = table.Column<long>(type: "bigint", nullable: false),
                    DiscoveredAtUtc = table.Column<DateTime>(type: "timestamp without time zone", nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    ApprovedByUserId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    ApprovedByName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    ApprovedAtUtc = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    RollbackConfirmed = table.Column<bool>(type: "boolean", nullable: false),
                    StartedAtUtc = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    ResultMessage = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    FinishedAtUtc = table.Column<DateTime>(type: "timestamp without time zone", nullable: true),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp without time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReleaseCandidates", x => x.Id);
                    table.CheckConstraint("CK_ReleaseCandidate_Approval", "\"Status\" NOT IN ('Approved', 'Installing') OR (\"ApprovedByUserId\" IS NOT NULL AND \"ApprovedAtUtc\" IS NOT NULL)");
                    table.CheckConstraint("CK_ReleaseCandidate_CommitSha", "\"CommitSha\" ~ '^[0-9a-f]{40}$'");
                    table.CheckConstraint("CK_ReleaseCandidate_Status", "\"Status\" IN ('Available', 'Approved', 'Installing', 'Installed', 'Failed', 'RolledBack', 'Rejected', 'Superseded', 'Expired')");
                    table.CheckConstraint("CK_ReleaseCandidate_Tests", "\"TestsPassed\" >= 0 AND \"TestsTotal\" >= \"TestsPassed\"");
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReleaseCandidates_CommitSha",
                table: "ReleaseCandidates",
                column: "CommitSha",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReleaseCandidates_CommittedAtUtc",
                table: "ReleaseCandidates",
                column: "CommittedAtUtc");

            migrationBuilder.CreateIndex(
                name: "IX_ReleaseCandidates_SingleActive",
                table: "ReleaseCandidates",
                column: "Status",
                unique: true,
                filter: "\"Status\" IN ('Approved', 'Installing')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ReleaseCandidates");
        }
    }
}
