using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyHub.VideoHosting.DAL.Migrations
{
    /// <summary>
    /// COOLING-OFF part 1: gives Entitlement the dates the server needs to actually enforce the
    /// withdrawal window (AccessFromUtc / WithdrawnAtUtc) plus the waiver-consent evidence
    /// (ConsentRecordedUtc / WaiverVersion), and pins "one ACTIVE entitlement per user/target" with a
    /// filtered unique index.
    ///
    /// Strictly ADDITIVE (migrations auto-apply at startup — nothing here drops or rewrites existing
    /// data): four nullable columns, a backfill that reproduces today's behaviour exactly
    /// (AccessFromUtc = GrantedAtUtc, so every existing entitlement keeps granting access at the same
    /// instant it does now), and one new index. The pre-existing lookup index is left untouched.
    /// </summary>
    public partial class AddEntitlementCoolingOffDates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "AccessFromUtc",
                table: "Entitlements",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ConsentRecordedUtc",
                table: "Entitlements",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "WaiverVersion",
                table: "Entitlements",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "WithdrawnAtUtc",
                table: "Entitlements",
                type: "timestamp with time zone",
                nullable: true);

            // BACKFILL — behaviour-preserving: every pre-existing entitlement already grants access from
            // the moment it was granted, so AccessFromUtc = GrantedAtUtc reproduces exactly that. Nobody
            // gains or loses access at deploy time; only purchases made AFTER this ship see a window.
            // Guarded on IS NULL so a re-run (or a partially applied deploy) cannot rewrite a real value.
            migrationBuilder.Sql(@"
                UPDATE ""Entitlements""
                SET ""AccessFromUtc"" = ""GrantedAtUtc""
                WHERE ""AccessFromUtc"" IS NULL;");

            // Make the filtered unique index below CREATABLE. Rows duplicated on (UserId, TargetType,
            // TargetId) should not exist — the webhook checks before granting — but a concurrent
            // redelivery could have raced past that check, and CREATE UNIQUE INDEX on a table with
            // duplicates FAILS. Since migrations auto-apply at startup, that failure would be a boot
            // loop, i.e. a full outage, so the duplicates are collapsed first.
            //
            // NON-DESTRUCTIVE: nothing is deleted. The OLDEST row per key stays ACTIVE (it carries the
            // original purchase's payment reference), and the redundant later copies are stamped
            // WithdrawnAtUtc = GrantedAtUtc — a zero-length lifetime, which is impossible for a genuine
            // withdrawal and therefore reads unambiguously as "superseded duplicate, never independently
            // live". Access is unchanged for every user: the surviving row grants exactly what the
            // duplicates did.
            migrationBuilder.Sql(@"
                WITH ranked AS (
                    SELECT ""Id"",
                           ROW_NUMBER() OVER (
                               PARTITION BY ""UserId"", ""TargetType"", ""TargetId""
                               ORDER BY ""GrantedAtUtc"" ASC, ""Id"" ASC) AS rn
                    FROM ""Entitlements""
                    WHERE ""WithdrawnAtUtc"" IS NULL
                )
                UPDATE ""Entitlements"" e
                SET ""WithdrawnAtUtc"" = e.""GrantedAtUtc""
                FROM ranked r
                WHERE e.""Id"" = r.""Id"" AND r.rn > 1;");

            // Exactly ONE ACTIVE entitlement per user/target, enforced by the database rather than by
            // app-level checks alone. FILTERED on WithdrawnAtUtc IS NULL so withdrawn rows remain as
            // history AND a buyer who withdrew can legally re-purchase the same target later.
            migrationBuilder.CreateIndex(
                name: "IX_Entitlements_UserId_TargetType_TargetId_Active",
                table: "Entitlements",
                columns: new[] { "UserId", "TargetType", "TargetId" },
                unique: true,
                filter: "\"WithdrawnAtUtc\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Entitlements_UserId_TargetType_TargetId_Active",
                table: "Entitlements");

            migrationBuilder.DropColumn(
                name: "AccessFromUtc",
                table: "Entitlements");

            migrationBuilder.DropColumn(
                name: "ConsentRecordedUtc",
                table: "Entitlements");

            migrationBuilder.DropColumn(
                name: "WaiverVersion",
                table: "Entitlements");

            migrationBuilder.DropColumn(
                name: "WithdrawnAtUtc",
                table: "Entitlements");
        }
    }
}
