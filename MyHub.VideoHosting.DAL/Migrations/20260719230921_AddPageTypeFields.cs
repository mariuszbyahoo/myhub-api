using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyHub.VideoHosting.DAL.Migrations
{
    /// <inheritdoc />
    public partial class AddPageTypeFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CleanUrl",
                table: "Pages",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NavCategory",
                table: "Pages",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "NavOrder",
                table: "Pages",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "RenderMode",
                table: "Pages",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "ShowInNav",
                table: "Pages",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // Data correctness (page-types redesign, phase 0): the seeded home page (showcase) is a
            // marketing page, so classify it MarketingSsr (= 1). Idempotent, touches only the IsHome row's
            // new column. No visible effect in phase 0 — rendering does not consume RenderMode yet.
            migrationBuilder.Sql("UPDATE \"Pages\" SET \"RenderMode\" = 1 WHERE \"IsHome\" = true;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CleanUrl",
                table: "Pages");

            migrationBuilder.DropColumn(
                name: "NavCategory",
                table: "Pages");

            migrationBuilder.DropColumn(
                name: "NavOrder",
                table: "Pages");

            migrationBuilder.DropColumn(
                name: "RenderMode",
                table: "Pages");

            migrationBuilder.DropColumn(
                name: "ShowInNav",
                table: "Pages");
        }
    }
}
