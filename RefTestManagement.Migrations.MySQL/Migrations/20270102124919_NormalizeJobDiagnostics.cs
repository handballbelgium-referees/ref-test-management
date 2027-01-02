using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Handball.Belgium.RefTestManagement.Migrations.MySQL.Migrations;

/// <inheritdoc />
public partial class _20270102124919_NormalizeJobDiagnostics : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Legacy text carries no trustworthy evidence, even when it resembles a current code.
        migrationBuilder.Sql("""
            UPDATE `Jobs`
            SET `ErrorMessage` = CASE
                WHEN CAST(`Disposition` AS BINARY) = _binary'ReconciliationRequired'
                    THEN 'DISPATCH_UNCERTAIN'
                WHEN CAST(`Disposition` AS BINARY) = _binary'ReissueRequired'
                     AND CAST(`JobType` AS BINARY) = _binary'ReportEmail'
                    THEN 'REPORT_REISSUE_REQUIRED'
                WHEN CAST(`Disposition` AS BINARY) = _binary'Obsolete'
                    THEN 'DELIVERY_OBSOLETE'
                WHEN CAST(`Status` AS BINARY) = _binary'Cancelled'
                    THEN 'JOB_CANCELLED'
                ELSE 'LEGACY_REVIEW'
            END
            WHERE `ErrorMessage` IS NOT NULL;
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // No schema change. Removed free text cannot be recovered by a downgrade.
    }
}
