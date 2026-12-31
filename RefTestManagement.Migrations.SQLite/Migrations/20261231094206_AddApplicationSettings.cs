using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Handball.Belgium.RefTestManagement.Migrations.SQLite.Migrations;

/// <inheritdoc />
public partial class _20261231094206_AddApplicationSettings : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ApplicationSettings",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                Revision = table.Column<long>(type: "INTEGER", nullable: false),
                FormatVersion = table.Column<int>(type: "INTEGER", nullable: false),
                Payload = table.Column<string>(type: "TEXT", maxLength: 4000, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ApplicationSettings", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "SettingsHostObservations",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                Role = table.Column<string>(type: "TEXT", maxLength: 8, nullable: false),
                BaselineMarker = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                CatalogVersion = table.Column<int>(type: "INTEGER", nullable: false),
                PollingIntervalSeconds = table.Column<int>(type: "INTEGER", nullable: false),
                BatchSize = table.Column<int>(type: "INTEGER", nullable: false),
                LastSeenUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                MatchedSinceUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                ObservedRevision = table.Column<long>(type: "INTEGER", nullable: false)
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
