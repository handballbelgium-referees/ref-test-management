using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Handball.Belgium.RefTestManagement.Migrations.MySQL.Migrations;

/// <inheritdoc />
public partial class _20270101132240_AddParticipantGroups : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ParticipantGroups",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "char(36)", nullable: false),
                Name = table.Column<string>(type: "varchar(100)", maxLength: 100, nullable: false),
                SearchName = table.Column<string>(type: "varchar(100)", maxLength: 100, nullable: false),
                NameKey = table.Column<string>(type: "varchar(66)", unicode: false, maxLength: 66, nullable: false),
                Version = table.Column<long>(type: "bigint", nullable: false),
                CreatedAtUtc = table.Column<long>(type: "bigint", nullable: false),
                UpdatedAtUtc = table.Column<long>(type: "bigint", nullable: false),
                RetiredAtUtc = table.Column<long>(type: "bigint", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ParticipantGroups", x => x.Id);
            })
            .Annotation("MySQL:Charset", "utf8mb4");

        migrationBuilder.CreateTable(
            name: "ParticipantGroupMembers",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "char(36)", nullable: false),
                GroupId = table.Column<Guid>(type: "char(36)", nullable: false),
                Version = table.Column<long>(type: "bigint", nullable: false),
                FirstName = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: false),
                LastName = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: false),
                Email = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: false),
                EmailLookupKey = table.Column<byte[]>(type: "varbinary(32)", maxLength: 32, nullable: false),
                ConfirmedAtUtc = table.Column<long>(type: "bigint", nullable: false),
                ExpiresAtUtc = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ParticipantGroupMembers", x => x.Id);
                table.ForeignKey(
                    name: "FK_ParticipantGroupMembers_ParticipantGroups_GroupId",
                    column: x => x.GroupId,
                    principalTable: "ParticipantGroups",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            })
            .Annotation("MySQL:Charset", "utf8mb4");

        migrationBuilder.CreateIndex(
            name: "IX_ParticipantGroupMembers_EmailLookupKey",
            table: "ParticipantGroupMembers",
            column: "EmailLookupKey");

        migrationBuilder.CreateIndex(
            name: "IX_ParticipantGroupMembers_ExpiresAtUtc_Id",
            table: "ParticipantGroupMembers",
            columns: new[] { "ExpiresAtUtc", "Id" });

        migrationBuilder.CreateIndex(
            name: "IX_ParticipantGroupMembers_GroupId_Id",
            table: "ParticipantGroupMembers",
            columns: new[] { "GroupId", "Id" });

        migrationBuilder.CreateIndex(
            name: "IX_ParticipantGroups_NameKey",
            table: "ParticipantGroups",
            column: "NameKey",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_ParticipantGroups_RetiredAtUtc_SearchName_Id",
            table: "ParticipantGroups",
            columns: new[] { "RetiredAtUtc", "SearchName", "Id" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ParticipantGroupMembers");

        migrationBuilder.DropTable(
            name: "ParticipantGroups");
    }
}
