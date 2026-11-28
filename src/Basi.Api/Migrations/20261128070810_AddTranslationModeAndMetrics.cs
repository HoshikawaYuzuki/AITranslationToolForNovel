using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Basi.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddTranslationModeAndMetrics : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Mode",
                table: "TranslationJobs",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "ContextAware");

            migrationBuilder.AddColumn<long>(
                name: "ProcessingDurationMs",
                table: "TranslationJobs",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "PromptVersion",
                table: "TranslationJobs",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "basi-ctx-v1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Mode",
                table: "TranslationJobs");

            migrationBuilder.DropColumn(
                name: "ProcessingDurationMs",
                table: "TranslationJobs");

            migrationBuilder.DropColumn(
                name: "PromptVersion",
                table: "TranslationJobs");
        }
    }
}
