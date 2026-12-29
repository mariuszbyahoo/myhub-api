using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyHub.VideoHosting.DAL.Migrations
{
    /// <inheritdoc />
    public partial class AddCatalogSortIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_VideosMetadata_LikeCount_CreatedOn_Id",
                table: "VideosMetadata",
                columns: new[] { "LikeCount", "CreatedOn", "Id" },
                descending: new[] { true, true, false });

            migrationBuilder.CreateIndex(
                name: "IX_VideosMetadata_ViewCount_CreatedOn_Id",
                table: "VideosMetadata",
                columns: new[] { "ViewCount", "CreatedOn", "Id" },
                descending: new[] { true, true, false });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_VideosMetadata_LikeCount_CreatedOn_Id",
                table: "VideosMetadata");

            migrationBuilder.DropIndex(
                name: "IX_VideosMetadata_ViewCount_CreatedOn_Id",
                table: "VideosMetadata");
        }
    }
}
