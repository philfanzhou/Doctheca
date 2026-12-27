using Doctheca.Database;
using Doctheca.Database.Entities;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Doctheca.Tests.Database;

[Collection(MigrationIntegrationCollection.Name)]
public sealed class ParseReviewMigrationTests(PostgreSqlMigrationFixture fixture)
{
    [Fact]
    public async Task ReviewUpgradeAndDocumentedRollbackPreserveMachineContent()
    {
        var database = await fixture.CreateDatabaseAsync();
        try
        {
            using var db = fixture.CreateContext(database);
            await db.GetService<IMigrator>().MigrateAsync(MigrationExecutor.AddDocumentOwnedStructureMigrationId);
            await MigrationGoldenStates.SeedBusinessRowsAsync(db);
            var original = await db.DocumentParseBlocks.AsNoTracking().SingleAsync();
            await new MigrationExecutor(db).ExecuteAsync();
            db.Add(new ParseReviewEntity { ParseId = original.ParseId, Revision = 1, Blocks = "[]" });
            db.Add(new ParseReviewImageEntity { ParseId = original.ParseId, Id = Guid.NewGuid(), ContentType = "image/png", Content = [1] });
            await db.SaveChangesAsync();
            await MigrationGoldenStates.ExecuteRawAsync(db, await File.ReadAllTextAsync(
                StructureMigrationTests.RollbackScriptPath(MigrationExecutor.CleanupMigrationId)));
            await MigrationGoldenStates.ExecuteRawAsync(db, await File.ReadAllTextAsync(
                StructureMigrationTests.RollbackScriptPath(MigrationExecutor.AddParseReviewsMigrationId)));
            (await db.DocumentParseBlocks.AsNoTracking().SingleAsync()).Should().BeEquivalentTo(original);
            (await MigrationGoldenStates.ReadAppliedHistoryAsync(db)).Should().EndWith(MigrationExecutor.AddDocumentOwnedStructureMigrationId);
            await new MigrationExecutor(db).ExecuteAsync();
            (await db.Set<ParseReviewEntity>().CountAsync()).Should().Be(0);
        }
        finally { await fixture.DropDatabaseAsync(database); }
    }
}
