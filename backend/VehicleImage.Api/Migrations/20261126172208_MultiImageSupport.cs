using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace VehicleImage.Api.Migrations
{
    /// <inheritdoc />
    public partial class MultiImageSupport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_VehicleImages_VehicleId",
                table: "VehicleImages");

            migrationBuilder.AddColumn<string>(
                name: "OriginalFileName",
                table: "VehicleImages",
                type: "nvarchar(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "TotalPixels",
                table: "VehicleImages",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.CreateIndex(
                name: "IX_VehicleImages_VehicleId",
                table: "VehicleImages",
                column: "VehicleId");

            migrationBuilder.Sql(
                "UPDATE [VehicleImages] SET [TotalPixels] = CAST([Width] AS BIGINT) * CAST([Height] AS BIGINT) WHERE [TotalPixels] <= 0;");

            migrationBuilder.AddCheckConstraint(
                name: "CK_VehicleImages_TotalPixels",
                table: "VehicleImages",
                sql: "[TotalPixels] > 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_VehicleImages_VehicleId",
                table: "VehicleImages");

            migrationBuilder.DropCheckConstraint(
                name: "CK_VehicleImages_TotalPixels",
                table: "VehicleImages");

            migrationBuilder.DropColumn(
                name: "OriginalFileName",
                table: "VehicleImages");

            migrationBuilder.DropColumn(
                name: "TotalPixels",
                table: "VehicleImages");

            migrationBuilder.CreateIndex(
                name: "IX_VehicleImages_VehicleId",
                table: "VehicleImages",
                column: "VehicleId",
                unique: true);
        }
    }
}
