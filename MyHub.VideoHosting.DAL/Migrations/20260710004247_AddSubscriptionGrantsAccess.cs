using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MyHub.VideoHosting.DAL.Migrations
{
    /// <inheritdoc />
    public partial class AddSubscriptionGrantsAccess : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // (Scaffolder also re-emitted the pre-existing AspNetUser{Tokens,Logins} varchar(128)->text drift;
            // removed by hand — prod is varchar(128) and this migration only adds the new column.)
            migrationBuilder.AddColumn<bool>(
                name: "SubscriptionGrantsAccess",
                table: "VideosMetadata",
                type: "boolean",
                nullable: false,
                defaultValue: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SubscriptionGrantsAccess",
                table: "VideosMetadata");
        }
    }
}
