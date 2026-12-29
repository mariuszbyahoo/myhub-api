using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyHub.VideoHosting.DAL.Migrations
{
    /// <inheritdoc />
    public partial class AddAboutPromoVideos : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AboutPromoVideos",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    VideosMetadataId = table.Column<Guid>(type: "uuid", nullable: false),
                    Position = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AboutPromoVideos", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AboutPromoVideos_VideosMetadata_VideosMetadataId",
                        column: x => x.VideosMetadataId,
                        principalTable: "VideosMetadata",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AboutPromoVideos_Position",
                table: "AboutPromoVideos",
                column: "Position");

            migrationBuilder.CreateIndex(
                name: "IX_AboutPromoVideos_VideosMetadataId",
                table: "AboutPromoVideos",
                column: "VideosMetadataId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AboutPromoVideos");
        }
    }
}
