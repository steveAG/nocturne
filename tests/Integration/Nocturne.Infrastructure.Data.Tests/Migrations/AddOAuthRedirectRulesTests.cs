using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Nocturne.Core.Models.Authorization;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.Infrastructure.Data.Tests.Migrations;

/// <summary>
/// Runs <c>AddOAuthRedirectRules</c> on a real PostgreSQL as the migrator over a database that already holds a site.
/// </summary>
public class AddOAuthRedirectRulesFixture : IAsyncLifetime
{
    private const string PriorMigration = "20261223031831_DropAppBuildLinks";

    internal string Migrator { get; private set; } = string.Empty;

    internal Guid ExistingSite { get; } = Guid.CreateVersion7();

    public async Task InitializeAsync()
    {
        var database = await SharedPostgres.CreateDatabaseAtMigrationAsync(PriorMigration, "add_oauth_redirect_rules");
        Migrator = database.MigratorConnectionString;
        await NpgsqlTestCommands.SeedTenantAsync(Migrator, ExistingSite, $"old-{ExistingSite:N}", "Existing");

        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(Migrator));
        await context.GetService<IMigrator>().MigrateAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;
}

[Trait("Category", "Integration")]
public class AddOAuthRedirectRulesTests(AddOAuthRedirectRulesFixture fixture) : IClassFixture<AddOAuthRedirectRulesFixture>
{
    [Fact]
    public async Task A_site_there_was_starts_with_the_default_rules() =>
        await ShouldHoldTheDefaultRulesAsync(fixture.ExistingSite);

    [Fact]
    public async Task A_row_inserted_without_the_columns_holds_the_default_rules()
    {
        var site = Guid.CreateVersion7();
        await NpgsqlTestCommands.SeedTenantAsync(fixture.Migrator, site, $"new-{site:N}", "New");

        await ShouldHoldTheDefaultRulesAsync(site);
    }

    /// <summary>The column defaults, the entity's and the record's are one set of rules.</summary>
    private async Task ShouldHoldTheDefaultRulesAsync(Guid site)
    {
        await using var context = new NocturneDbContext(TestContexts.MigrationsOptions(fixture.Migrator));
        var stored = await context.Set<TenantEntity>().AsNoTracking().SingleAsync(t => t.Id == site);

        foreach (var held in new[] { stored, new TenantEntity() })
        {
            new OAuthRedirectRules(
                    held.OAuthRedirectPresetIds,
                    held.OAuthAllowLoopbackRedirects,
                    held.OAuthRedirectAddresses,
                    held.OAuthCheckAllAppRedirects)
                .Should().BeEquivalentTo(OAuthRedirectRules.Default);
        }

        OAuthRedirectRules.Default.Should().BeEquivalentTo(
            new OAuthRedirectRules(["claude", "chatgpt"], false, [], true));
    }
}
