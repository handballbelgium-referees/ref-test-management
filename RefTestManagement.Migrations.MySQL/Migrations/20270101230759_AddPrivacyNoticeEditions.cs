using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Handball.Belgium.RefTestManagement.Migrations.MySQL.Migrations;

/// <inheritdoc />
public partial class _20270101230759_AddPrivacyNoticeEditions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "PrivacyNoticeEditions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "char(36)", nullable: false),
                NoticeVersion = table.Column<string>(type: "varchar(32)", unicode: false, maxLength: 32, nullable: false),
                EffectiveDate = table.Column<DateOnly>(type: "date", nullable: false),
                EffectiveAtUtc = table.Column<long>(type: "bigint", nullable: false),
                Document = table.Column<string>(type: "longtext", nullable: false),
                Digest = table.Column<string>(type: "varchar(64)", unicode: false, maxLength: 64, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PrivacyNoticeEditions", x => x.Id);
            })
            .Annotation("MySQL:Charset", "utf8mb4");

        migrationBuilder.CreateTable(
            name: "RefTestNoticeEvidence",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "char(36)", nullable: false),
                RefTestId = table.Column<Guid>(type: "char(36)", nullable: false),
                EditionId = table.Column<Guid>(type: "char(36)", nullable: false),
                Language = table.Column<string>(type: "varchar(2)", unicode: false, maxLength: 2, nullable: false),
                Purpose = table.Column<int>(type: "int", nullable: false),
                OfferedRevision = table.Column<long>(type: "bigint", nullable: true),
                ReplayKey = table.Column<string>(type: "varchar(40)", unicode: false, maxLength: 40, nullable: false),
                AcceptedAtUtc = table.Column<long>(type: "bigint", nullable: false),
                StartedAtUtc = table.Column<long>(type: "bigint", nullable: true),
                Version = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RefTestNoticeEvidence", x => x.Id);
                table.ForeignKey(
                    name: "FK_RefTestNoticeEvidence_PrivacyNoticeEditions_EditionId",
                    column: x => x.EditionId,
                    principalTable: "PrivacyNoticeEditions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_RefTestNoticeEvidence_RefTests_RefTestId",
                    column: x => x.RefTestId,
                    principalTable: "RefTests",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            })
            .Annotation("MySQL:Charset", "utf8mb4");

        migrationBuilder.CreateIndex(
            name: "IX_PrivacyNoticeEditions_EffectiveAtUtc",
            table: "PrivacyNoticeEditions",
            column: "EffectiveAtUtc",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_PrivacyNoticeEditions_EffectiveDate",
            table: "PrivacyNoticeEditions",
            column: "EffectiveDate",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_PrivacyNoticeEditions_NoticeVersion",
            table: "PrivacyNoticeEditions",
            column: "NoticeVersion",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_RefTestNoticeEvidence_EditionId",
            table: "RefTestNoticeEvidence",
            column: "EditionId");

        migrationBuilder.CreateIndex(
            name: "IX_RefTestNoticeEvidence_RefTestId_Purpose_OfferedRevision",
            table: "RefTestNoticeEvidence",
            columns: new[] { "RefTestId", "Purpose", "OfferedRevision" });

        migrationBuilder.CreateIndex(
            name: "IX_RefTestNoticeEvidence_RefTestId_ReplayKey",
            table: "RefTestNoticeEvidence",
            columns: new[] { "RefTestId", "ReplayKey" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "RefTestNoticeEvidence");

        migrationBuilder.DropTable(
            name: "PrivacyNoticeEditions");
    }
}
