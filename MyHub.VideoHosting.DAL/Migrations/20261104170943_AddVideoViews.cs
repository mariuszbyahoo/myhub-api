using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyHub.VideoHosting.DAL.Migrations
{
    /// <inheritdoc />
    public partial class AddVideoViews : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "ViewCount",
                table: "VideosMetadata",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.CreateTable(
                name: "VideoViews",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    VideoId = table.Column<Guid>(type: "uuid", nullable: false),
                    ViewerKey = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    ViewedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_VideoViews", x => x.Id);
                    table.ForeignKey(
                        name: "FK_VideoViews_VideosMetadata_VideoId",
                        column: x => x.VideoId,
                        principalTable: "VideosMetadata",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_VideoViews_VideoId_ViewerKey_ViewedAt",
                table: "VideoViews",
                columns: new[] { "VideoId", "ViewerKey", "ViewedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "VideoViews");

            migrationBuilder.DropColumn(
                name: "ViewCount",
                table: "VideosMetadata");
        }
    }
}
