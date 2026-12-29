using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyHub.VideoHosting.DAL.Migrations
{
    /// <inheritdoc />
    public partial class AddFeaturedVideos : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // NOTE: the scaffolder also emitted AlterColumn ops turning AspNetUserTokens/AspNetUserLogins
            // key columns from varchar(128) -> text (a pre-existing snapshot/toolchain drift, NOT part of
            // this feature). They were removed by hand: prod is varchar(128) and this migration must only
            // add the FeaturedVideos table. The snapshot was reverted to match.
            migrationBuilder.CreateTable(
                name: "FeaturedVideos",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    VideoMetadataId = table.Column<Guid>(type: "uuid", nullable: false),
                    Position = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FeaturedVideos", x => x.Id);
                    table.ForeignKey(
                        name: "FK_FeaturedVideos_VideosMetadata_VideoMetadataId",
                        column: x => x.VideoMetadataId,
                        principalTable: "VideosMetadata",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FeaturedVideos_Position",
                table: "FeaturedVideos",
                column: "Position");

            migrationBuilder.CreateIndex(
                name: "IX_FeaturedVideos_VideoMetadataId",
                table: "FeaturedVideos",
                column: "VideoMetadataId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FeaturedVideos");
        }
    }
}
