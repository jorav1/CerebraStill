using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CerebraStill.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddBookFigures : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "BookFigures",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    BookId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PageNumber = table.Column<int>(type: "INTEGER", nullable: false),
                    FigureIndex = table.Column<int>(type: "INTEGER", nullable: false),
                    CaptionText = table.Column<string>(type: "TEXT", nullable: true),
                    BoundsLeft = table.Column<double>(type: "REAL", nullable: true),
                    BoundsBottom = table.Column<double>(type: "REAL", nullable: true),
                    BoundsWidth = table.Column<double>(type: "REAL", nullable: true),
                    BoundsHeight = table.Column<double>(type: "REAL", nullable: true),
                    WidthInSamples = table.Column<int>(type: "INTEGER", nullable: false),
                    HeightInSamples = table.Column<int>(type: "INTEGER", nullable: false),
                    ImageHash = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BookFigures", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BookFigures_Books_BookId",
                        column: x => x.BookId,
                        principalTable: "Books",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_BookFigures_BookId",
                table: "BookFigures",
                column: "BookId");

            migrationBuilder.CreateIndex(
                name: "IX_BookFigures_BookId_PageNumber_FigureIndex",
                table: "BookFigures",
                columns: new[] { "BookId", "PageNumber", "FigureIndex" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "BookFigures");
        }
    }
}
