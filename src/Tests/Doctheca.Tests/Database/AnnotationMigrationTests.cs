using Doctheca.Database;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Doctheca.Tests.Database;

[Collection(MigrationIntegrationCollection.Name)]
public sealed class AnnotationMigrationTests(PostgreSqlMigrationFixture fixture) : IAsyncLifetime
{
    private string _database = null!;
    public async Task InitializeAsync() => _database = await fixture.CreateDatabaseAsync();
    public Task DisposeAsync() => fixture.DropDatabaseAsync(_database);

    [Fact]
    public async Task PopulatedPageVersion_UpgradeAddsOnlyNullableFootnoteAndKeepsEveryExistingValue()
    {
        using var context = fixture.CreateContext(_database);
        await context.GetService<IMigrator>().MigrateAsync(MigrationExecutor.AddDocumentParsePagesMigrationId);
        await SeedAsync(context);
        var before = await ExistingRowsAsync(context);
        var columns = await MigrationGoldenStates.ReadLegacyColumnShapeAsync(context, MigrationExecutor.AllTableNames);
        var constraints = await MigrationGoldenStates.ReadLegacyConstraintShapeAsync(context, MigrationExecutor.AllTableNames);
        var executor = new MigrationExecutor(context);
        (await executor.InspectAsync()).Should().Be(MigrationExecutor.DatabaseState.PendingMigrations);
        await executor.ExecuteAsync();
        (await executor.InspectAsync()).Should().Be(MigrationExecutor.DatabaseState.CurrentVersionCompatible);
        (await MigrationGoldenStates.ReadAppliedHistoryAsync(context)).Should().Equal(MigrationGoldenStates.AllIds);
        (await ExistingRowsAsync(context)).Should().Equal(before);
        var afterColumns = await MigrationGoldenStates.ReadLegacyColumnShapeAsync(context, MigrationExecutor.AllTableNames);
        afterColumns.Should().Contain("document_parse_blocks.footnote:text:null");
        afterColumns.Where(column => !column.StartsWith("document_parse_blocks.footnote:") && !column.StartsWith("structure_levels.required:")).Should().Equal(columns);
        (await MigrationGoldenStates.ReadLegacyConstraintShapeAsync(context, MigrationExecutor.AllTableNames)).Should().Equal(constraints);
        (await context.DocumentParseBlocks.SingleAsync()).Footnote.Should().BeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Down_RestoresExactPageVersionAndOnlyDiscardsFootnotes(bool documentedSql)
    {
        var reference = await fixture.CreateDatabaseAsync();
        try
        {
            using var previous = fixture.CreateContext(reference);
            await previous.GetService<IMigrator>().MigrateAsync(MigrationExecutor.AddDocumentParsePagesMigrationId);
            using var context = fixture.CreateContext(_database);
            await new MigrationExecutor(context).ExecuteAsync();
            await SeedAsync(context);
            await context.Database.ExecuteSqlAsync($"UPDATE document_parse_blocks SET footnote = {"新注释\nα"}");
            var before = await ExistingRowsAsync(context);
            if (documentedSql)
            {
                await MigrationGoldenStates.ExecuteRawAsync(context, await File.ReadAllTextAsync(
                    StructureMigrationTests.RollbackScriptPath(MigrationExecutor.CleanupMigrationId)));
                await MigrationGoldenStates.ExecuteRawAsync(context, await File.ReadAllTextAsync(
                    StructureMigrationTests.RollbackScriptPath(MigrationExecutor.AddParseReviewsMigrationId)));
                await MigrationGoldenStates.ExecuteRawAsync(context, await File.ReadAllTextAsync(
                    StructureMigrationTests.RollbackScriptPath(MigrationExecutor.AddDocumentOwnedStructureMigrationId)));
                await MigrationGoldenStates.ExecuteRawAsync(context, await File.ReadAllTextAsync(
                    StructureMigrationTests.RollbackScriptPath(MigrationExecutor.AddRequiredStructureLevelsMigrationId)));
                await MigrationGoldenStates.ExecuteRawAsync(context, await File.ReadAllTextAsync(
                    StructureMigrationTests.RollbackScriptPath(MigrationExecutor.ClassifyLevelLessTitlesMigrationId)));
                await MigrationGoldenStates.ExecuteRawAsync(context, await File.ReadAllTextAsync(
                    StructureMigrationTests.RollbackScriptPath(MigrationExecutor.AddBlockFootnotesMigrationId)));
            }
            else
                await context.GetService<IMigrator>().MigrateAsync(MigrationExecutor.AddDocumentParsePagesMigrationId);
            (await ExistingRowsAsync(context)).Should().Equal(before);
            (await MigrationGoldenStates.ReadAppliedHistoryAsync(context)).Should().Equal(MigrationGoldenStates.AllIds.Take(4));
            (await MigrationGoldenStates.ReadLegacyColumnShapeAsync(context, MigrationExecutor.AllTableNames)).Should()
                .Equal(await MigrationGoldenStates.ReadLegacyColumnShapeAsync(previous, MigrationExecutor.AllTableNames));
            (await MigrationGoldenStates.ReadLegacyConstraintShapeAsync(context, MigrationExecutor.AllTableNames)).Should()
                .Equal(await MigrationGoldenStates.ReadLegacyConstraintShapeAsync(previous, MigrationExecutor.AllTableNames));
            var executor = new MigrationExecutor(context);
            (await executor.InspectAsync()).Should().Be(MigrationExecutor.DatabaseState.PendingMigrations);
            await executor.ExecuteAsync();
            (await executor.InspectAsync()).Should().Be(MigrationExecutor.DatabaseState.CurrentVersionCompatible);
            (await ExistingRowsAsync(context)).Should().Equal(before);
            (await context.DocumentParseBlocks.SingleAsync()).Footnote.Should().BeNull();
        }
        finally { await fixture.DropDatabaseAsync(reference); }
    }

    [Theory]
    [InlineData("unrecorded")]
    [InlineData("missing")]
    [InlineData("wrong-type")]
    [InlineData("unknown-history")]
    public async Task ConflictingSchemaOrHistory_IsRefusedWithoutWrites(string scenario)
    {
        using var context = fixture.CreateContext(_database);
        if (scenario == "unrecorded")
        {
            await context.GetService<IMigrator>().MigrateAsync(MigrationExecutor.AddDocumentParsePagesMigrationId);
            await MigrationGoldenStates.ExecuteRawAsync(context, "ALTER TABLE document_parse_blocks ADD COLUMN footnote text");
        }
        else
        {
            await new MigrationExecutor(context).ExecuteAsync();
            await MigrationGoldenStates.ExecuteRawAsync(context, scenario switch
            {
                "missing" => "ALTER TABLE document_parse_blocks DROP COLUMN footnote",
                "wrong-type" => "ALTER TABLE document_parse_blocks ALTER COLUMN footnote TYPE varchar(10)",
                _ => "INSERT INTO \"__EFMigrationsHistory\" VALUES ('29990101000000_Unknown', '10.0.13')"
            });
        }
        var history = await MigrationGoldenStates.ReadAppliedHistoryAsync(context);
        var columns = await MigrationGoldenStates.ReadLegacyColumnShapeAsync(context, MigrationExecutor.AllTableNames);
        var executor = new MigrationExecutor(context);
        (await executor.InspectAsync()).Should().Be(scenario == "unknown-history"
            ? MigrationExecutor.DatabaseState.VersionTooNew : MigrationExecutor.DatabaseState.InspectionFailed);
        await Assert.ThrowsAsync<InvalidOperationException>(() => executor.ExecuteAsync());
        (await MigrationGoldenStates.ReadAppliedHistoryAsync(context)).Should().Equal(history);
        (await MigrationGoldenStates.ReadLegacyColumnShapeAsync(context, MigrationExecutor.AllTableNames)).Should().Equal(columns);
    }

    private static async Task SeedAsync(DocthecaDbContext context)
    {
        await PageMigrationTests.SeedAllEarlierTablesAsync(context);
        await context.Database.ExecuteSqlAsync($"UPDATE document_parse_blocks SET caption = {"原图题\nβ"}");
        await context.Database.ExecuteSqlAsync($"INSERT INTO document_parse_pages VALUES ({MigrationGoldenStates.ParseId}, 1, {"页一"}, {"synthetic"})");
    }

    private static async Task<List<string>> ExistingRowsAsync(DocthecaDbContext context)
    {
        var rows = new List<string>();
        foreach (var table in MigrationExecutor.PreOwnershipTableNames)
        {
            await context.Database.OpenConnectionAsync();
            try
            {
                await using var command = context.Database.GetDbConnection().CreateCommand();
                command.CommandText = $"SELECT '{table}:' || ({MigrationGoldenStates.LegacyRowJson(table)} - 'footnote' - 'required')::text FROM {table} t ORDER BY 1";
                await using var reader = await command.ExecuteReaderAsync();
                while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
            }
            finally { await context.Database.CloseConnectionAsync(); }
        }
        return rows;
    }
}
