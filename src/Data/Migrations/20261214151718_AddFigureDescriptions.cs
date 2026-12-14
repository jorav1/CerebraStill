using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CerebraStill.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddFigureDescriptions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "DescribedUtc",
                table: "BookFigures",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Description",
                table: "BookFigures",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DescriptionModel",
                table: "BookFigures",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DescriptionPromptVersion",
                table: "BookFigures",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DescribedUtc",
                table: "BookFigures");

            migrationBuilder.DropColumn(
                name: "Description",
                table: "BookFigures");

            migrationBuilder.DropColumn(
                name: "DescriptionModel",
                table: "BookFigures");

            migrationBuilder.DropColumn(
                name: "DescriptionPromptVersion",
                table: "BookFigures");
        }
    }
}
