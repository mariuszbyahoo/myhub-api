using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyHub.VideoHosting.DAL.Migrations
{
    /// <inheritdoc />
    public partial class AddVideoMetadataJobId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "JobId",
                table: "VideosMetadata",
                type: "uuid",
                nullable: true);

            // One-time backfill for legacy rows: the job id was only ever embedded in the master-playlist
            // path (videos/{jobId}/master.m3u8). This is the LAST place that parses it out — going forward
            // JobId is written explicitly by the processing job. Guarded so only a well-formed uuid segment
            // is cast.
            migrationBuilder.Sql(@"
UPDATE ""VideosMetadata""
SET ""JobId"" = split_part(""HlsMasterPlaylistPath"", '/', 2)::uuid
WHERE ""HlsMasterPlaylistPath"" LIKE 'videos/%/master.m3u8'
  AND split_part(""HlsMasterPlaylistPath"", '/', 2) ~ '^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "JobId",
                table: "VideosMetadata");
        }
    }
}
