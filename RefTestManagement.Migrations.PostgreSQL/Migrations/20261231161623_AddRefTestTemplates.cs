using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Handball.Belgium.RefTestManagement.Migrations.PostgreSQL.Migrations;

/// <inheritdoc />
public partial class _20261231161623_AddRefTestTemplates : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "RefTestTemplates",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                SearchName = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                NameKey = table.Column<string>(type: "character varying(66)", unicode: false, maxLength: 66, nullable: false),
                CreatedAtUtc = table.Column<long>(type: "bigint", nullable: false),
                UpdatedAtUtc = table.Column<long>(type: "bigint", nullable: false),
                RetiredAtUtc = table.Column<long>(type: "bigint", nullable: true),
                Version = table.Column<long>(type: "bigint", nullable: false),
                ConfigurationJson = table.Column<string>(type: "character varying(327680)", maxLength: 327680, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RefTestTemplates", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_RefTestTemplates_NameKey",
            table: "RefTestTemplates",
            column: "NameKey",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_RefTestTemplates_RetiredAtUtc_SearchName_Id",
            table: "RefTestTemplates",
            columns: new[] { "RetiredAtUtc", "SearchName", "Id" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "RefTestTemplates");
    }
}
