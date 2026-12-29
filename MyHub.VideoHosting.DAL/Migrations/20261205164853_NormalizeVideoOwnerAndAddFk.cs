using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyHub.VideoHosting.DAL.Migrations
{
    /// <inheritdoc />
    public partial class NormalizeVideoOwnerAndAddFk : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Before this migration the upload paths recorded the uploader inconsistently (the stac path read a
            // "sub" claim JwtBearer never produces -> NULL; the cookie path stored the user NAME, i.e. an email).
            // Map every value that identifies a real user (case-insensitively) to that user's exact Id, and
            // NULL the rest, so the FK below can be created on a populated database. NULL = admin-managed,
            // which is what those films effectively were. Not reversible: the nulled values were never ids.
            migrationBuilder.Sql(@"
UPDATE ""VideosMetadata"" v
SET ""OwnerId"" = (SELECT u.""Id"" FROM ""AspNetUsers"" u WHERE lower(u.""Id"") = lower(v.""OwnerId"") LIMIT 1)
WHERE v.""OwnerId"" IS NOT NULL;");
            migrationBuilder.Sql(@"
UPDATE ""ProcessingJobs"" j
SET ""UploaderId"" = (SELECT u.""Id"" FROM ""AspNetUsers"" u WHERE lower(u.""Id"") = lower(j.""UploaderId"") LIMIT 1)
WHERE j.""UploaderId"" IS NOT NULL;");

            migrationBuilder.CreateIndex(
                name: "IX_VideosMetadata_OwnerId",
                table: "VideosMetadata",
                column: "OwnerId");

            migrationBuilder.AddForeignKey(
                name: "FK_VideosMetadata_AspNetUsers_OwnerId",
                table: "VideosMetadata",
                column: "OwnerId",
                principalTable: "AspNetUsers",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_VideosMetadata_AspNetUsers_OwnerId",
                table: "VideosMetadata");

            migrationBuilder.DropIndex(
                name: "IX_VideosMetadata_OwnerId",
                table: "VideosMetadata");
        }
    }
}
