using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AuctionRealTime.Migrations
{
    /// <inheritdoc />
    public partial class AddDutchAuction : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DropIntervalSeconds",
                table: "Lots",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "MinPrice",
                table: "Lots",
                type: "numeric(12,2)",
                precision: 12,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Type",
                table: "Lots",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DropIntervalSeconds",
                table: "Lots");

            migrationBuilder.DropColumn(
                name: "MinPrice",
                table: "Lots");

            migrationBuilder.DropColumn(
                name: "Type",
                table: "Lots");
        }
    }
}
