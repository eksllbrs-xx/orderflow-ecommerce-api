using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace OrderFlow.Api.Data.Migrations
{
    /// <inheritdoc />
    public partial class ReportIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_orders_CreatedUtc",
                table: "orders",
                column: "CreatedUtc");

            migrationBuilder.CreateIndex(
                name: "IX_order_history_To_AtUtc_OrderId",
                table: "order_history",
                columns: new[] { "To", "AtUtc", "OrderId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_orders_CreatedUtc",
                table: "orders");

            migrationBuilder.DropIndex(
                name: "IX_order_history_To_AtUtc_OrderId",
                table: "order_history");
        }
    }
}
