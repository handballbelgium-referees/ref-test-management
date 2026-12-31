using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Handball.Belgium.RefTestManagement.Migrations.MySQL.Migrations;

/// <inheritdoc />
public partial class _20261230210529_AddExamSessions : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "ExamSessionEntryId",
            table: "RefTests",
            type: "char(36)",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "ExamSessions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "char(36)", nullable: false),
                CreationRequestId = table.Column<Guid>(type: "char(36)", nullable: false),
                Name = table.Column<string>(type: "varchar(256)", maxLength: 256, nullable: false),
                TitleId = table.Column<Guid>(type: "char(36)", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                Settings = table.Column<string>(type: "longtext", nullable: false),
                RosterLockedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                Version = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ExamSessions", x => x.Id);
                table.ForeignKey(
                    name: "FK_ExamSessions_RefTestTitles_TitleId",
                    column: x => x.TitleId,
                    principalTable: "RefTestTitles",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            })
            .Annotation("MySQL:Charset", "utf8mb4");

        migrationBuilder.CreateTable(
            name: "ExamSessionSubmissions",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "char(36)", nullable: false),
                SessionId = table.Column<Guid>(type: "char(36)", nullable: false),
                RequestId = table.Column<Guid>(type: "char(36)", nullable: false),
                Operation = table.Column<string>(type: "varchar(16)", maxLength: 16, nullable: false),
                CommittedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                CommittedVersion = table.Column<long>(type: "bigint", nullable: false),
                Outcomes = table.Column<string>(type: "longtext", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ExamSessionSubmissions", x => x.Id);
                table.UniqueConstraint("AK_ExamSessionSubmissions_SessionId_RequestId", x => new { x.SessionId, x.RequestId });
                table.ForeignKey(
                    name: "FK_ExamSessionSubmissions_ExamSessions_SessionId",
                    column: x => x.SessionId,
                    principalTable: "ExamSessions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            })
            .Annotation("MySQL:Charset", "utf8mb4");

        migrationBuilder.CreateTable(
            name: "ExamSessionEntries",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "char(36)", nullable: false),
                SessionId = table.Column<Guid>(type: "char(36)", nullable: false),
                SubmissionId = table.Column<Guid>(type: "char(36)", nullable: false),
                SubmittedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                RowKey = table.Column<Guid>(type: "char(36)", nullable: false),
                Position = table.Column<int>(type: "int", nullable: false),
                Version = table.Column<long>(type: "bigint", nullable: false),
                Disposition = table.Column<string>(type: "varchar(24)", maxLength: 24, nullable: false),
                Failure = table.Column<string>(type: "varchar(32)", maxLength: 32, nullable: true),
                ProtectedMatch = table.Column<string>(type: "varchar(2048)", maxLength: 2048, nullable: true),
                EmailLookupKey = table.Column<byte[]>(type: "varbinary(32)", maxLength: 32, nullable: true),
                RetryExpiresAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                RejectedMatchCount = table.Column<int>(type: "int", nullable: false),
                RetryBlockedUntilUtc = table.Column<DateTime>(type: "datetime(6)", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ExamSessionEntries", x => x.Id);
                table.ForeignKey(
                    name: "FK_ExamSessionEntries_ExamSessionSubmissions_SessionId_Submissi~",
                    columns: x => new { x.SessionId, x.SubmissionId },
                    principalTable: "ExamSessionSubmissions",
                    principalColumns: new[] { "SessionId", "RequestId" },
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_ExamSessionEntries_ExamSessions_SessionId",
                    column: x => x.SessionId,
                    principalTable: "ExamSessions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            })
            .Annotation("MySQL:Charset", "utf8mb4");

        migrationBuilder.CreateIndex(
            name: "IX_RefTests_ExamSessionEntryId",
            table: "RefTests",
            column: "ExamSessionEntryId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_ExamSessionEntries_EmailLookupKey",
            table: "ExamSessionEntries",
            column: "EmailLookupKey");

        migrationBuilder.CreateIndex(
            name: "IX_ExamSessionEntries_RetryExpiresAtUtc",
            table: "ExamSessionEntries",
            column: "RetryExpiresAtUtc");

        migrationBuilder.CreateIndex(
            name: "IX_ExamSessionEntries_SessionId_RowKey",
            table: "ExamSessionEntries",
            columns: new[] { "SessionId", "RowKey" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_ExamSessionEntries_SessionId_SubmissionId_Position",
            table: "ExamSessionEntries",
            columns: new[] { "SessionId", "SubmissionId", "Position" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_ExamSessionEntries_SessionId_SubmittedAtUtc_Position_Id",
            table: "ExamSessionEntries",
            columns: new[] { "SessionId", "SubmittedAtUtc", "Position", "Id" });

        migrationBuilder.CreateIndex(
            name: "IX_ExamSessions_CreatedAtUtc_Id",
            table: "ExamSessions",
            columns: new[] { "CreatedAtUtc", "Id" });

        migrationBuilder.CreateIndex(
            name: "IX_ExamSessions_CreationRequestId",
            table: "ExamSessions",
            column: "CreationRequestId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_ExamSessions_TitleId",
            table: "ExamSessions",
            column: "TitleId");

        migrationBuilder.AddForeignKey(
            name: "FK_RefTests_ExamSessionEntries_ExamSessionEntryId",
            table: "RefTests",
            column: "ExamSessionEntryId",
            principalTable: "ExamSessionEntries",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_RefTests_ExamSessionEntries_ExamSessionEntryId",
            table: "RefTests");

        migrationBuilder.DropTable(
            name: "ExamSessionEntries");

        migrationBuilder.DropTable(
            name: "ExamSessionSubmissions");

        migrationBuilder.DropTable(
            name: "ExamSessions");

        migrationBuilder.DropIndex(
            name: "IX_RefTests_ExamSessionEntryId",
            table: "RefTests");

        migrationBuilder.DropColumn(
            name: "ExamSessionEntryId",
            table: "RefTests");
    }
}
