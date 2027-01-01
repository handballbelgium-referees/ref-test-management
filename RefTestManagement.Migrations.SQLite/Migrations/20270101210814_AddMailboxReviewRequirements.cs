using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Handball.Belgium.RefTestManagement.Migrations.SQLite.Migrations;

/// <inheritdoc />
public partial class _20270101210814_AddMailboxReviewRequirements : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "Authority",
            table: "PrivacyWithdrawalBatchTargets",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<long>(
            name: "HeldAtUtc",
            table: "PrivacyWithdrawalBatchTargets",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "MailboxReviewRequirementId",
            table: "PrivacyWithdrawalBatchTargets",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "PrivatelyHandledAtUtc",
            table: "PrivacyWithdrawalBatchTargets",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "HeldAtUtc",
            table: "PersonalDataExportRequests",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "MailboxReviewRequirementId",
            table: "PersonalDataExportRequests",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "PrivatelyHandledAtUtc",
            table: "PersonalDataExportRequests",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "MailboxReviewRequirements",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "TEXT", nullable: false),
                EmailLookupKey = table.Column<byte[]>(type: "BLOB", maxLength: 32, nullable: false),
                Reason = table.Column<int>(type: "INTEGER", nullable: false),
                RaisedAtUtc = table.Column<long>(type: "INTEGER", nullable: false),
                ReviewDueAtUtc = table.Column<long>(type: "INTEGER", nullable: false),
                Version = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MailboxReviewRequirements", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_PrivacyWithdrawalBatchTargets_MailboxReview",
            table: "PrivacyWithdrawalBatchTargets",
            columns: new[] { "MailboxReviewRequirementId", "HeldAtUtc", "Id" });

        migrationBuilder.CreateIndex(
            name: "IX_PersonalDataExportRequests_MailboxReview",
            table: "PersonalDataExportRequests",
            columns: new[] { "MailboxReviewRequirementId", "HeldAtUtc", "Id" });

        migrationBuilder.CreateIndex(
            name: "IX_MailboxReviewRequirements_EmailLookupKey",
            table: "MailboxReviewRequirements",
            column: "EmailLookupKey",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_MailboxReviewRequirements_ReviewDueAtUtc_Id",
            table: "MailboxReviewRequirements",
            columns: new[] { "ReviewDueAtUtc", "Id" });

        migrationBuilder.AddForeignKey(
            name: "FK_PersonalDataExportRequests_MailboxReviewRequirements_MailboxReviewRequirementId",
            table: "PersonalDataExportRequests",
            column: "MailboxReviewRequirementId",
            principalTable: "MailboxReviewRequirements",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);

        migrationBuilder.AddForeignKey(
            name: "FK_PrivacyWithdrawalBatchTargets_MailboxReviewRequirements_MailboxReviewRequirementId",
            table: "PrivacyWithdrawalBatchTargets",
            column: "MailboxReviewRequirementId",
            principalTable: "MailboxReviewRequirements",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_PersonalDataExportRequests_MailboxReviewRequirements_MailboxReviewRequirementId",
            table: "PersonalDataExportRequests");

        migrationBuilder.DropForeignKey(
            name: "FK_PrivacyWithdrawalBatchTargets_MailboxReviewRequirements_MailboxReviewRequirementId",
            table: "PrivacyWithdrawalBatchTargets");

        migrationBuilder.DropTable(
            name: "MailboxReviewRequirements");

        migrationBuilder.DropIndex(
            name: "IX_PrivacyWithdrawalBatchTargets_MailboxReview",
            table: "PrivacyWithdrawalBatchTargets");

        migrationBuilder.DropIndex(
            name: "IX_PersonalDataExportRequests_MailboxReview",
            table: "PersonalDataExportRequests");

        migrationBuilder.DropColumn(
            name: "Authority",
            table: "PrivacyWithdrawalBatchTargets");

        migrationBuilder.DropColumn(
            name: "HeldAtUtc",
            table: "PrivacyWithdrawalBatchTargets");

        migrationBuilder.DropColumn(
            name: "MailboxReviewRequirementId",
            table: "PrivacyWithdrawalBatchTargets");

        migrationBuilder.DropColumn(
            name: "PrivatelyHandledAtUtc",
            table: "PrivacyWithdrawalBatchTargets");

        migrationBuilder.DropColumn(
            name: "HeldAtUtc",
            table: "PersonalDataExportRequests");

        migrationBuilder.DropColumn(
            name: "MailboxReviewRequirementId",
            table: "PersonalDataExportRequests");

        migrationBuilder.DropColumn(
            name: "PrivatelyHandledAtUtc",
            table: "PersonalDataExportRequests");
    }
}
