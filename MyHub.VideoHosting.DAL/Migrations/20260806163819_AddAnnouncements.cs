using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyHub.VideoHosting.DAL.Migrations
{
    /// <summary>
    /// MyHub news, part 1: the announcement store behind the release-notes / maintenance-window popup.
    ///
    /// <para>
    /// STRICTLY ADDITIVE, which matters because migrations auto-apply at container start while the
    /// PREVIOUS build may still be serving requests. Three brand-new tables; not one existing table is
    /// altered, no column is dropped and nothing is backfilled. No statement here rewrites a table or takes
    /// a lock on one — CREATE TABLE locks only the relation it is creating, and CREATE INDEX on a table
    /// created moments earlier in the same migration has nothing to block. The single foreign key
    /// (AnnouncementDismissals → Announcements) also points at a table this migration just created, so it
    /// never touches live data. Login and playback cannot be affected.
    /// </para>
    /// <para>
    /// All three tables arrive EMPTY, so behaviour is unchanged until the startup seeder reads a
    /// <c>.changes/*.md</c> file or an admin creates a notice — and GET /api/announcements/active returning
    /// an empty array is its normal case anyway.
    /// </para>
    /// <para>
    /// Two design points worth not undoing. (1) AnnouncementSeedLog is keyed on the SLUG and is separate
    /// from Announcements on purpose: seeding idempotency is measured against the log, so deleting a
    /// seeded announcement is permanent instead of being undone by the next restart. (2) The unique index
    /// on Announcements.Slug is FILTERED to non-NULL — admin-authored rows carry no slug, and many of them
    /// must be able to coexist.
    /// </para>
    /// <para>
    /// The enum columns are stored as integers (EF's default) with store defaults, Audience defaulting to
    /// the NARROWEST value, AdminOnly = 2. Those defaults only ever apply to an insert that bypassed the
    /// application: the model marks the enums ValueGeneratedNever, so EF always writes the value it was
    /// given (see AppDbContext for why that is load-bearing). Storage is also unrelated to the wire format
    /// — the DTO enums carry type-level JsonStringEnumConverters so the API speaks NAMES, per the KAN-43
    /// post-mortem on CoolingOffMode.
    /// </para>
    /// </summary>
    public partial class AddAnnouncements : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Announcements",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    Slug = table.Column<string>(type: "text", nullable: true),
                    Kind = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    Title = table.Column<string>(type: "text", nullable: false),
                    BodyMarkdown = table.Column<string>(type: "text", nullable: false),
                    PublishFromUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    WindowStartUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    WindowEndUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Audience = table.Column<int>(type: "integer", nullable: false, defaultValue: 2),
                    Severity = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    Source = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                    CreatedByUserId = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Announcements", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AnnouncementSeedLog",
                columns: table => new
                {
                    Slug = table.Column<string>(type: "text", nullable: false),
                    SeededAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AnnouncementSeedLog", x => x.Slug);
                });

            migrationBuilder.CreateTable(
                name: "AnnouncementDismissals",
                columns: table => new
                {
                    AnnouncementId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "text", nullable: false),
                    DismissedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AnnouncementDismissals", x => new { x.AnnouncementId, x.UserId });
                    table.ForeignKey(
                        name: "FK_AnnouncementDismissals_Announcements_AnnouncementId",
                        column: x => x.AnnouncementId,
                        principalTable: "Announcements",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AnnouncementDismissals_UserId",
                table: "AnnouncementDismissals",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_Announcements_PublishFromUtc_ExpiresUtc",
                table: "Announcements",
                columns: new[] { "PublishFromUtc", "ExpiresUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_Announcements_Slug",
                table: "Announcements",
                column: "Slug",
                unique: true,
                filter: "\"Slug\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AnnouncementDismissals");

            migrationBuilder.DropTable(
                name: "AnnouncementSeedLog");

            migrationBuilder.DropTable(
                name: "Announcements");
        }
    }
}
