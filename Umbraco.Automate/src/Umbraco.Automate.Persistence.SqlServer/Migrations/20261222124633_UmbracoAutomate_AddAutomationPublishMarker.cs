using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Umbraco.Automate.Persistence.SqlServer.Migrations
{
    /// <inheritdoc />
    public partial class UmbracoAutomate_AddAutomationPublishMarker : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "PublishMarkerSetUtc",
                table: "umbracoAutomateAutomation",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "PublishedAfterMessageId",
                table: "umbracoAutomateAutomation",
                type: "bigint",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PublishMarkerSetUtc",
                table: "umbracoAutomateAutomation");

            migrationBuilder.DropColumn(
                name: "PublishedAfterMessageId",
                table: "umbracoAutomateAutomation");
        }
    }
}
