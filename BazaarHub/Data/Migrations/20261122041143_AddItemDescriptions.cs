using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BazaarHub.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddItemDescriptions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Description only exists on databases that already ran the later
            // AddItemDescription migration, so the drop must be conditional.
            migrationBuilder.Sql("""
                IF COL_LENGTH(N'Items', N'Description') IS NOT NULL
                    ALTER TABLE [Items] DROP COLUMN [Description];
                """);

            migrationBuilder.AddColumn<string>(
                name: "FullDescription",
                table: "Items",
                type: "nvarchar(max)",
                maxLength: 5000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ShortDescription",
                table: "Items",
                type: "nvarchar(250)",
                maxLength: 250,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FullDescription",
                table: "Items");

            migrationBuilder.DropColumn(
                name: "ShortDescription",
                table: "Items");

            migrationBuilder.AddColumn<string>(
                name: "Description",
                table: "Items",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);
        }
    }
}