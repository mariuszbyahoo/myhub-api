using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyHub.VideoHosting.DAL.Migrations
{
    /// <inheritdoc />
    public partial class AddVrDescriptorFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "Is3d",
                table: "VideosMetadata",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScreenType",
                table: "VideosMetadata",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StereoMode",
                table: "VideosMetadata",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "Is3d",
                table: "ProcessingJobs",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ScreenType",
                table: "ProcessingJobs",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StereoMode",
                table: "ProcessingJobs",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Is3d",
                table: "VideosMetadata");

            migrationBuilder.DropColumn(
                name: "ScreenType",
                table: "VideosMetadata");

            migrationBuilder.DropColumn(
                name: "StereoMode",
                table: "VideosMetadata");

            migrationBuilder.DropColumn(
                name: "Is3d",
                table: "ProcessingJobs");

            migrationBuilder.DropColumn(
                name: "ScreenType",
                table: "ProcessingJobs");

            migrationBuilder.DropColumn(
                name: "StereoMode",
                table: "ProcessingJobs");
        }
    }
}
