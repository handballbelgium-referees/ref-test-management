using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Handball.Belgium.RefTestManagement.Migrations.SqlServer.Migrations;

/// <inheritdoc />
public partial class _20270102124953_NormalizeJobDiagnostics : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Legacy text carries no trustworthy evidence, even when it resembles a current code.
        migrationBuilder.Sql("""
            UPDATE [Jobs]
            SET [ErrorMessage] = CASE
                WHEN [Disposition] COLLATE Latin1_General_100_BIN2 = N'ReconciliationRequired'
                     AND DATALENGTH([Disposition]) = DATALENGTH(N'ReconciliationRequired')
                    THEN 'DISPATCH_UNCERTAIN'
                WHEN [Disposition] COLLATE Latin1_General_100_BIN2 = N'ReissueRequired'
                     AND DATALENGTH([Disposition]) = DATALENGTH(N'ReissueRequired')
                     AND [JobType] COLLATE Latin1_General_100_BIN2 = N'ReportEmail'
                     AND DATALENGTH([JobType]) = DATALENGTH(N'ReportEmail')
                    THEN 'REPORT_REISSUE_REQUIRED'
                WHEN [Disposition] COLLATE Latin1_General_100_BIN2 = N'Obsolete'
                     AND DATALENGTH([Disposition]) = DATALENGTH(N'Obsolete')
                    THEN 'DELIVERY_OBSOLETE'
                WHEN [Status] COLLATE Latin1_General_100_BIN2 = N'Cancelled'
                     AND DATALENGTH([Status]) = DATALENGTH(N'Cancelled')
                    THEN 'JOB_CANCELLED'
                ELSE 'LEGACY_REVIEW'
            END
            WHERE [ErrorMessage] IS NOT NULL;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // No schema change. Removed free text cannot be recovered by a downgrade.
    }
}
