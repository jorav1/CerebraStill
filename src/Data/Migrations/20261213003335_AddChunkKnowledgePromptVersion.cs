using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CerebraStill.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddChunkKnowledgePromptVersion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PromptVersion",
                table: "ChunkKnowledge",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PromptVersion",
                table: "ChunkKnowledge");
        }
    }
}
