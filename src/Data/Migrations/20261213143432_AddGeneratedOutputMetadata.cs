using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CerebraStill.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddGeneratedOutputMetadata : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "EstimatedReadingMinutes",
                table: "GeneratedOutputs",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "EstimatedSpeakingMinutes",
                table: "GeneratedOutputs",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Model",
                table: "GeneratedOutputs",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PromptVersion",
                table: "GeneratedOutputs",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Title",
                table: "GeneratedOutputs",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EstimatedReadingMinutes",
                table: "GeneratedOutputs");

            migrationBuilder.DropColumn(
                name: "EstimatedSpeakingMinutes",
                table: "GeneratedOutputs");

            migrationBuilder.DropColumn(
                name: "Model",
                table: "GeneratedOutputs");

            migrationBuilder.DropColumn(
                name: "PromptVersion",
                table: "GeneratedOutputs");

            migrationBuilder.DropColumn(
                name: "Title",
                table: "GeneratedOutputs");
        }
    }
}
