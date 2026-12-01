using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SkyMate.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddConversationSoftDeleteAndMessageFeedback : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "DeletedAt",
                table: "AiConversations",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsDeleted",
                table: "AiConversations",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IsHelpful",
                table: "AiConversationMessages",
                type: "bit",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_AiConversations_UserId_IsDeleted_UpdatedAt",
                table: "AiConversations",
                columns: new[] { "UserId", "IsDeleted", "UpdatedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_AiConversations_UserId_IsDeleted_UpdatedAt",
                table: "AiConversations");

            migrationBuilder.DropColumn(
                name: "DeletedAt",
                table: "AiConversations");

            migrationBuilder.DropColumn(
                name: "IsDeleted",
                table: "AiConversations");

            migrationBuilder.DropColumn(
                name: "IsHelpful",
                table: "AiConversationMessages");
        }
    }
}
