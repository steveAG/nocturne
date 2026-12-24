using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Nocturne.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    [OverlapSafe]
    public partial class AddOAuthRedirectRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "oauth_allow_loopback_redirects",
                table: "tenants",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "oauth_check_all_app_redirects",
                table: "tenants",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<string[]>(
                name: "oauth_redirect_addresses",
                table: "tenants",
                type: "text[]",
                nullable: false,
                defaultValue: new string[0]);

            migrationBuilder.AddColumn<string[]>(
                name: "oauth_redirect_presets",
                table: "tenants",
                type: "text[]",
                nullable: false,
                defaultValue: new[] { "claude", "chatgpt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "oauth_allow_loopback_redirects",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "oauth_check_all_app_redirects",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "oauth_redirect_addresses",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "oauth_redirect_presets",
                table: "tenants");
        }
    }
}
