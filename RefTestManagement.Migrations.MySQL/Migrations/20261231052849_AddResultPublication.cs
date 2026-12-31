using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Handball.Belgium.RefTestManagement.Migrations.MySQL.Migrations;

/// <inheritdoc />
public partial class _20261231052849_AddResultPublication : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "PublicationKey",
            table: "RefTests",
            type: "char(36)",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "PublicationNeedsReview",
            table: "RefTests",
            type: "tinyint(1)",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<string>(
            name: "PublicationPolicy",
            table: "RefTests",
            type: "longtext",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "ReviewPublicationCycle",
            table: "RefTests",
            type: "bigint",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "ReviewPublicationTrigger",
            table: "RefTests",
            type: "int",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "ScorePublicationCycle",
            table: "RefTests",
            type: "bigint",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "ScorePublicationTrigger",
            table: "RefTests",
            type: "int",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "review_published_at_utc",
            table: "RefTests",
            type: "bigint",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "score_published_at_utc",
            table: "RefTests",
            type: "bigint",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "AnswerKeyExposed",
            table: "ExamSessions",
            type: "tinyint(1)",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<long>(
            name: "NextPublicationCheckUtc",
            table: "ExamSessions",
            type: "bigint",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "PublicationClosedAtUtc",
            table: "ExamSessions",
            type: "bigint",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "PublicationCycle",
            table: "ExamSessions",
            type: "bigint",
            nullable: false,
            defaultValue: 1L);

        migrationBuilder.AddColumn<long>(
            name: "PublicationRevision",
            table: "ExamSessions",
            type: "bigint",
            nullable: false,
            defaultValue: 1L);

        migrationBuilder.CreateTable(
            name: "PublicationReceipts",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "char(36)", nullable: false),
                RequestId = table.Column<Guid>(type: "char(36)", nullable: false),
                ActorHash = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false),
                IntentHash = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false),
                ScoresReleased = table.Column<int>(type: "int", nullable: false),
                ReviewsReleased = table.Column<int>(type: "int", nullable: false),
                Notifications = table.Column<int>(type: "int", nullable: false),
                CommittedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PublicationReceipts", x => x.Id);
            })
            .Annotation("MySQL:Charset", "utf8mb4");

        migrationBuilder.CreateTable(
            name: "ResultDeliveryIntents",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "char(36)", nullable: false),
                RefTestId = table.Column<Guid>(type: "char(36)", nullable: false),
                CompletionKey = table.Column<Guid>(type: "char(36)", nullable: false),
                Content = table.Column<string>(type: "varchar(16)", maxLength: 16, nullable: false),
                RequestId = table.Column<Guid>(type: "char(36)", nullable: false),
                Status = table.Column<string>(type: "varchar(24)", maxLength: 24, nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                DueAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                DispatchStartedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                AcceptedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                Version = table.Column<long>(type: "bigint", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ResultDeliveryIntents", x => x.Id);
            })
            .Annotation("MySQL:Charset", "utf8mb4");

        migrationBuilder.CreateTable(
            name: "SessionPublicationCycles",
            columns: table => new
            {
                SessionId = table.Column<Guid>(type: "char(36)", nullable: false),
                Cycle = table.Column<long>(type: "bigint", nullable: false),
                ClosedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                ReopenedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SessionPublicationCycles", x => new { x.SessionId, x.Cycle });
                table.ForeignKey(
                    name: "FK_SessionPublicationCycles_ExamSessions_SessionId",
                    column: x => x.SessionId,
                    principalTable: "ExamSessions",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            })
            .Annotation("MySQL:Charset", "utf8mb4");

        migrationBuilder.AddCheckConstraint(
            name: "CK_RefTests_ReviewRequiresScore",
            table: "RefTests",
            sql: "review_published_at_utc IS NULL OR (score_published_at_utc IS NOT NULL AND review_published_at_utc >= score_published_at_utc)");

        migrationBuilder.CreateIndex(
            name: "IX_ExamSessions_NextPublicationCheckUtc_Id",
            table: "ExamSessions",
            columns: new[] { "NextPublicationCheckUtc", "Id" });

        migrationBuilder.CreateIndex(
            name: "IX_PublicationReceipts_RequestId",
            table: "PublicationReceipts",
            column: "RequestId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_ResultDeliveryIntents_RefTestId_Status",
            table: "ResultDeliveryIntents",
            columns: new[] { "RefTestId", "Status" });

        migrationBuilder.CreateIndex(
            name: "IX_ResultDeliveryIntents_Status_DueAtUtc",
            table: "ResultDeliveryIntents",
            columns: new[] { "Status", "DueAtUtc" });

        migrationBuilder.CreateIndex(
            name: "UX_ResultDeliveryIntents_Completion_Stage_Request",
            table: "ResultDeliveryIntents",
            columns: new[] { "CompletionKey", "Content", "RequestId" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "PublicationReceipts");

        migrationBuilder.DropTable(
            name: "ResultDeliveryIntents");

        migrationBuilder.DropTable(
            name: "SessionPublicationCycles");

        migrationBuilder.DropCheckConstraint(
            name: "CK_RefTests_ReviewRequiresScore",
            table: "RefTests");

        migrationBuilder.DropIndex(
            name: "IX_ExamSessions_NextPublicationCheckUtc_Id",
            table: "ExamSessions");

        migrationBuilder.DropColumn(
            name: "PublicationKey",
            table: "RefTests");

        migrationBuilder.DropColumn(
            name: "PublicationNeedsReview",
            table: "RefTests");

        migrationBuilder.DropColumn(
            name: "PublicationPolicy",
            table: "RefTests");

        migrationBuilder.DropColumn(
            name: "ReviewPublicationCycle",
            table: "RefTests");

        migrationBuilder.DropColumn(
            name: "ReviewPublicationTrigger",
            table: "RefTests");

        migrationBuilder.DropColumn(
            name: "ScorePublicationCycle",
            table: "RefTests");

        migrationBuilder.DropColumn(
            name: "ScorePublicationTrigger",
            table: "RefTests");

        migrationBuilder.DropColumn(
            name: "review_published_at_utc",
            table: "RefTests");

        migrationBuilder.DropColumn(
            name: "score_published_at_utc",
            table: "RefTests");

        migrationBuilder.DropColumn(
            name: "AnswerKeyExposed",
            table: "ExamSessions");

        migrationBuilder.DropColumn(
            name: "NextPublicationCheckUtc",
            table: "ExamSessions");

        migrationBuilder.DropColumn(
            name: "PublicationClosedAtUtc",
            table: "ExamSessions");

        migrationBuilder.DropColumn(
            name: "PublicationCycle",
            table: "ExamSessions");

        migrationBuilder.DropColumn(
            name: "PublicationRevision",
            table: "ExamSessions");
    }
}
