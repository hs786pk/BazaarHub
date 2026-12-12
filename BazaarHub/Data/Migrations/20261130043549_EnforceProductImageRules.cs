using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BazaarHub.Data.Migrations
{
    /// <inheritdoc />
    public partial class EnforceProductImageRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Repair rows the old race could have produced before adding the rules.
            migrationBuilder.Sql("""
                WITH r AS (
                    SELECT Id, ROW_NUMBER() OVER (PARTITION BY ItemId ORDER BY SortOrder, Id) - 1 AS n
                    FROM [ProductImages])
                UPDATE p SET p.SortOrder = r.n
                FROM [ProductImages] p JOIN r ON r.Id = p.Id;
                """);

            migrationBuilder.Sql("""
                WITH r AS (
                    SELECT Id, ROW_NUMBER() OVER (PARTITION BY ItemId ORDER BY IsPrimary DESC, SortOrder) AS n
                    FROM [ProductImages])
                UPDATE p SET p.IsPrimary = CASE WHEN r.n = 1 THEN 1 ELSE 0 END
                FROM [ProductImages] p JOIN r ON r.Id = p.Id;
                """);

            migrationBuilder.DropIndex(
                name: "IX_ProductImages_ItemId",
                table: "ProductImages");

            migrationBuilder.CreateIndex(
                name: "IX_ProductImages_ItemId",
                table: "ProductImages",
                column: "ItemId",
                unique: true,
                filter: "[IsPrimary] = 1");

            migrationBuilder.CreateIndex(
                name: "IX_ProductImages_ItemId_SortOrder",
                table: "ProductImages",
                columns: new[] { "ItemId", "SortOrder" },
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_ProductImages_SortOrder",
                table: "ProductImages",
                sql: "[SortOrder] >= 0 AND [SortOrder] < 10");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ProductImages_SortOrder",
                table: "ProductImages");

            migrationBuilder.DropIndex(
                name: "IX_ProductImages_ItemId_SortOrder",
                table: "ProductImages");

            migrationBuilder.DropIndex(
                name: "IX_ProductImages_ItemId",
                table: "ProductImages");

            migrationBuilder.CreateIndex(
                name: "IX_ProductImages_ItemId",
                table: "ProductImages",
                column: "ItemId");
        }
    }
}