using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyHub.VideoHosting.DAL.Migrations
{
    /// <summary>
    /// BYO OpenAI key part 1: the per-instance encrypted secret store, so a deploy-per-customer client
    /// can set their OWN OpenAI key from the admin panel instead of the operator SSHing in to edit
    /// deploy/.env.
    ///
    /// Strictly ADDITIVE (migrations auto-apply at startup): ONE new table, nothing existing is altered,
    /// dropped or backfilled. Empty on arrival, so behaviour is unchanged until an admin writes a key —
    /// the resolver falls back to the OpenAI:ApiKey configuration value exactly as before.
    ///
    /// CipherText holds ASP.NET Data Protection output, never plaintext. Its key ring is persisted to the
    /// mounted volume dataprotection_keys:/keys — lose that volume and every row here becomes permanently
    /// undecryptable, which degrades to "not configured" (env fallback) rather than an error.
    ///
    /// UNIQUE on Name makes a write an upsert and stops a stale duplicate row shadowing the live value.
    /// UpdatedByUserId is audit only and deliberately NOT a foreign key: a cascade from MyHubUser would
    /// delete the client's credential when the admin account that set it is removed.
    /// </summary>
    public partial class AddInstanceSecrets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "InstanceSecrets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    Name = table.Column<string>(type: "text", nullable: false),
                    CipherText = table.Column<string>(type: "text", nullable: false),
                    UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedByUserId = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InstanceSecrets", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_InstanceSecrets_Name",
                table: "InstanceSecrets",
                column: "Name",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "InstanceSecrets");
        }
    }
}
