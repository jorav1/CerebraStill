using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CerebraStill.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddGeneratedOutputFocusInstructions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "FocusInstructions",
                table: "GeneratedOutputs",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FocusInstructions",
                table: "GeneratedOutputs");
        }
    }
}
