using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Umbraco.Automate.Persistence.Sqlite.Migrations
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
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "PublishedAfterMessageId",
                table: "umbracoAutomateAutomation",
                type: "INTEGER",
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
