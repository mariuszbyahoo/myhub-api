using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyHub.VideoHosting.DAL.Migrations
{
    /// <inheritdoc />
    public partial class AccessModel_IsPublic_Rename_PriceAmount : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // (Scaffolder also re-emitted the pre-existing AspNetUser{Tokens,Logins} varchar(128)->text drift;
            // removed by hand — this migration only touches the access model. VideoType is KEPT (dead column,
            // dropped in a follow-up once the new model is proven live).)

            // Rename in place — data preserved (no drop/add).
            migrationBuilder.RenameColumn(
                name: "SubscriptionGrantsAccess",
                table: "VideosMetadata",
                newName: "IncludedInSubscription");

            // New authoritative public flag. Default FALSE (fail-closed), then backfilled ONLY where the old
            // tier string was 'free'; anything unrecognised stays gated.
            migrationBuilder.AddColumn<bool>(
                name: "IsPublic",
                table: "VideosMetadata",
                type: "boolean",
                nullable: false,
                defaultValue: false);
            migrationBuilder.Sql("UPDATE \"VideosMetadata\" SET \"IsPublic\" = (lower(\"VideoType\") = 'free');");

            // Local record of the immutable Stripe amount+currency (nullable for the one legacy price row).
            migrationBuilder.AddColumn<string>(
                name: "Currency",
                table: "ContentPrices",
                type: "text",
                nullable: true);
            migrationBuilder.AddColumn<long>(
                name: "UnitAmount",
                table: "ContentPrices",
                type: "bigint",
                nullable: true);
            // Backfill the ONE pre-existing active content price (15 zł / pln — verified the single row).
            migrationBuilder.Sql("UPDATE \"ContentPrices\" SET \"UnitAmount\" = 1500, \"Currency\" = 'pln' WHERE \"UnitAmount\" IS NULL AND \"TargetType\" = 0 AND \"Active\" = true;");

            // At most one ACTIVE price per target (verified no target currently has two).
            migrationBuilder.CreateIndex(
                name: "IX_ContentPrices_TargetType_TargetId",
                table: "ContentPrices",
                columns: new[] { "TargetType", "TargetId" },
                unique: true,
                filter: "\"Active\" = true");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ContentPrices_TargetType_TargetId",
                table: "ContentPrices");

            migrationBuilder.DropColumn(
                name: "IsPublic",
                table: "VideosMetadata");

            migrationBuilder.DropColumn(
                name: "Currency",
                table: "ContentPrices");

            migrationBuilder.DropColumn(
                name: "UnitAmount",
                table: "ContentPrices");

            migrationBuilder.RenameColumn(
                name: "IncludedInSubscription",
                table: "VideosMetadata",
                newName: "SubscriptionGrantsAccess");
        }
    }
}
