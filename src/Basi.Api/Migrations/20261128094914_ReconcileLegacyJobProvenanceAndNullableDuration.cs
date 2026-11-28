using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Basi.Api.Migrations
{
    /// <inheritdoc />
    public partial class ReconcileLegacyJobProvenanceAndNullableDuration : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "PromptVersion",
                table: "TranslationJobs",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "legacy",
                oldClrType: typeof(string),
                oldType: "character varying(32)",
                oldMaxLength: 32,
                oldDefaultValue: "basi-ctx-v1");

            migrationBuilder.AlterColumn<long>(
                name: "ProcessingDurationMs",
                table: "TranslationJobs",
                type: "bigint",
                nullable: true,
                oldClrType: typeof(long),
                oldType: "bigint",
                oldDefaultValue: 0L);

            // Reconcile pre-BASI-005 / unmeasured ContextAware rows without overwriting
            // jobs that have verifiable BASI-005 evidence (Direct mode/prompt or >0ms duration).
            migrationBuilder.Sql("""
                UPDATE "TranslationJobs"
                SET "PromptVersion" = 'legacy',
                    "ProcessingDurationMs" = NULL
                WHERE "Mode" = 'ContextAware'
                  AND "PromptVersion" = 'basi-ctx-v1'
                  AND ("ProcessingDurationMs" IS NULL OR "ProcessingDurationMs" = 0);

                UPDATE "TranslationJobs"
                SET "ProcessingDurationMs" = NULL
                WHERE "CompletedSegments" = 0
                  AND "Status" IN ('Created', 'Queued', 'WaitingForApiKey')
                  AND ("ProcessingDurationMs" IS NULL OR "ProcessingDurationMs" = 0);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                UPDATE "TranslationJobs"
                SET "ProcessingDurationMs" = 0
                WHERE "ProcessingDurationMs" IS NULL;

                UPDATE "TranslationJobs"
                SET "PromptVersion" = 'basi-ctx-v1'
                WHERE "PromptVersion" IN ('legacy', 'mixed');
                """);

            migrationBuilder.AlterColumn<string>(
                name: "PromptVersion",
                table: "TranslationJobs",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "basi-ctx-v1",
                oldClrType: typeof(string),
                oldType: "character varying(32)",
                oldMaxLength: 32,
                oldDefaultValue: "legacy");

            migrationBuilder.AlterColumn<long>(
                name: "ProcessingDurationMs",
                table: "TranslationJobs",
                type: "bigint",
                nullable: false,
                defaultValue: 0L,
                oldClrType: typeof(long),
                oldType: "bigint",
                oldNullable: true);
        }
    }
}
