using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Handball.Belgium.RefTestManagement.Migrations.SQLite.Migrations;

/// <inheritdoc />
public partial class _20270102124617_NormalizeJobDiagnostics : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Legacy text carries no trustworthy evidence, even when it resembles a current code.
        migrationBuilder.Sql("""
            UPDATE "Jobs"
            SET "ErrorMessage" = CASE
                WHEN "Disposition" COLLATE BINARY = 'ReconciliationRequired'
                    THEN 'DISPATCH_UNCERTAIN'
                WHEN "Disposition" COLLATE BINARY = 'ReissueRequired'
                     AND "JobType" COLLATE BINARY = 'ReportEmail'
                    THEN 'REPORT_REISSUE_REQUIRED'
                WHEN "Disposition" COLLATE BINARY = 'Obsolete'
                    THEN 'DELIVERY_OBSOLETE'
                WHEN "Status" COLLATE BINARY = 'Cancelled'
                    THEN 'JOB_CANCELLED'
                ELSE 'LEGACY_REVIEW'
            END
            WHERE "ErrorMessage" IS NOT NULL;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // No schema change. Removed free text cannot be recovered by a downgrade.
    }
}
