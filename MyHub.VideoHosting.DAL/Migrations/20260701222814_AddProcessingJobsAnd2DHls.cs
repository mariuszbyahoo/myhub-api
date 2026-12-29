using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyHub.VideoHosting.DAL.Migrations
{
    /// <inheritdoc />
    public partial class AddProcessingJobsAnd2DHls : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AvailableQualities",
                table: "VideosMetadata",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HlsMasterPlaylistPath",
                table: "VideosMetadata",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OwnerId",
                table: "VideosMetadata",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "VideoFormat",
                table: "VideosMetadata",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "ProcessingJobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    SourceFileName = table.Column<string>(type: "text", nullable: false),
                    SourceStoragePath = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    ErrorMessage = table.Column<string>(type: "text", nullable: true),
                    Title = table.Column<string>(type: "text", nullable: false),
                    Description = table.Column<string>(type: "text", nullable: false),
                    Length = table.Column<string>(type: "text", nullable: false),
                    VideoType = table.Column<string>(type: "text", nullable: false),
                    VideoFormat = table.Column<int>(type: "integer", nullable: false),
                    ThumbnailFileName = table.Column<string>(type: "text", nullable: true),
                    VideoMetadataId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    UploaderId = table.Column<string>(type: "text", nullable: true),
                    ProgressPercent = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProcessingJobs", x => x.Id);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProcessingJobs");

            migrationBuilder.DropColumn(
                name: "AvailableQualities",
                table: "VideosMetadata");

            migrationBuilder.DropColumn(
                name: "HlsMasterPlaylistPath",
                table: "VideosMetadata");

            migrationBuilder.DropColumn(
                name: "OwnerId",
                table: "VideosMetadata");

            migrationBuilder.DropColumn(
                name: "VideoFormat",
                table: "VideosMetadata");
        }
    }
}
