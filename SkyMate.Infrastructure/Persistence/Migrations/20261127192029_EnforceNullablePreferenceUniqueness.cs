using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SkyMate.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class EnforceNullablePreferenceUniqueness : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_UserPreferences_UserId_Type_Interest",
                table: "UserPreferences",
                columns: new[] { "UserId", "Type", "Interest" },
                unique: true,
                filter: "[Pace] IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_UserPreferences_UserId_Type_Interest",
                table: "UserPreferences");
        }
    }
}
