using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Handball.Belgium.RefTestManagement.Migrations.PostgreSQL.Migrations;

/// <inheritdoc />
public partial class _20261231094211_AddApplicationSettings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ApplicationSettings",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Revision = table.Column<long>(type: "bigint", nullable: false),
                FormatVersion = table.Column<int>(type: "integer", nullable: false),
                Payload = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ApplicationSettings", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "SettingsHostObservations",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Role = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                BaselineMarker = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                CatalogVersion = table.Column<int>(type: "integer", nullable: false),
                PollingIntervalSeconds = table.Column<int>(type: "integer", nullable: false),
                BatchSize = table.Column<int>(type: "integer", nullable: false),
                LastSeenUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                MatchedSinceUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                ObservedRevision = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SettingsHostObservations", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_SettingsHostObservations_LastSeenUtc",
            table: "SettingsHostObservations",
            column: "LastSeenUtc");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ApplicationSettings");

        migrationBuilder.DropTable(
            name: "SettingsHostObservations");
    }
}
