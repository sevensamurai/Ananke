using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Knowledge;
using Npgsql;
using Shouldly;

namespace Ananke.Postgres.Tests.Containers;

/// <summary>
/// Each row's length in occurrences, which <see cref="PostgresKnowledgeStore"/> keeps in the column <c>tsv_length</c>
/// for keyword search, against the same sum over the row's <c>tsvector</c> after each write.
/// </summary>
[TestFixture]
public class PostgresRowLengthTests
{
    private static readonly IEmbeddingModel Embedder = new HashedEmbedder(3);

    [Test]
    public async Task Length_AfterInsertsAndUpdates_IsTheRowsOccurrences()
    {
        var table = PostgresDatabase.NewTable("row_length");
        var store = new PostgresKnowledgeStore(PostgresDatabase.Require(), Embedder, new PostgresKnowledgeOptions { Table = table });

        await store.UpsertAsync([
            Doc("a", "the plan is the plan"),
            Doc("b", "the telemetry backend is SigNoz"),
            Doc("c", ""),
        ]);
        (await LengthsAsync(table)).ShouldBe([("a", 5, 5), ("b", 5, 5), ("c", 0, 0)]);

        await store.UpsertAsync([Doc("a", "plan"), Doc("c", "SigNoz, SigNoz and SigNoz again")]);
        (await LengthsAsync(table)).ShouldBe([("a", 1, 1), ("b", 5, 5), ("c", 5, 5)]);

        await ExecuteAsync(PostgresDatabase.Require(), $"UPDATE {table} SET text = 'one two three' WHERE id = 'b'");
        (await LengthsAsync(table)).ShouldBe([("a", 1, 1), ("b", 3, 3), ("c", 5, 5)]);
    }

    [Test]
    public async Task Length_ATableMadeWithoutIt_IsAddedAndFilledOnFirstUse()
    {
        var table = PostgresDatabase.NewTable("row_length_old");
        var dataSource = PostgresDatabase.Require();
        await ExecuteAsync(dataSource,
            "CREATE EXTENSION IF NOT EXISTS vector; " +
            $"CREATE TABLE {table} (id text PRIMARY KEY, text text NOT NULL, metadata jsonb NOT NULL DEFAULT '{{}}', " +
            "tsv tsvector GENERATED ALWAYS AS (to_tsvector('simple', text)) STORED, embedding vector(3) NOT NULL); " +
            $"INSERT INTO {table} (id, text, embedding) VALUES " +
            "('a', 'the telemetry backend is SigNoz', '[1,0,0]'), ('b', 'the plan is the plan, the plan', '[0,1,0]')");
        var store = new PostgresKnowledgeStore(dataSource, Embedder, new PostgresKnowledgeOptions { Table = table });

        var results = await store.SearchAsync("telemetry", new SearchOptions { Mode = SearchMode.Sparse });

        results.Select(r => r.Id).ShouldBe(["a"]);
        (await LengthsAsync(table)).ShouldBe([("a", 5, 5), ("b", 7, 7)]);

        await store.UpsertAsync([Doc("c", "the plan for telemetry")]);
        (await LengthsAsync(table)).ShouldBe([("a", 5, 5), ("b", 7, 7), ("c", 4, 4)]);
    }

    [Test]
    public async Task Length_ATableWhoseTsvIsUnderAnotherConfiguration_FollowsItsTsv()
    {
        var table = PostgresDatabase.NewTable("row_length_en");
        var dataSource = PostgresDatabase.Require();
        await ExecuteAsync(dataSource,
            "CREATE EXTENSION IF NOT EXISTS vector; " +
            $"CREATE TABLE {table} (id text PRIMARY KEY, text text NOT NULL, metadata jsonb NOT NULL DEFAULT '{{}}', " +
            "tsv tsvector GENERATED ALWAYS AS (to_tsvector('english', text)) STORED, embedding vector(3) NOT NULL); " +
            $"INSERT INTO {table} (id, text, embedding) VALUES ('a', 'the plan is the plan', '[1,0,0]')");
        var store = new PostgresKnowledgeStore(dataSource, Embedder, new PostgresKnowledgeOptions { Table = table });

        await store.UpsertAsync([Doc("b", "the telemetry backend is SigNoz")]);

        (await LengthsAsync(table)).ShouldBe([("a", 2, 2), ("b", 3, 3)]);
    }

    private static KnowledgeDocument Doc(string id, string text) => new() { Id = id, Text = text };

    /// <summary>Each row's id, its kept length, and its occurrences summed over its <c>tsvector</c>.</summary>
    private static async Task<List<(string Id, int Kept, int Summed)>> LengthsAsync(string table)
    {
        var rows = new List<(string, int, int)>();
        await using var command = PostgresDatabase.Require().CreateCommand(
            "SELECT id, tsv_length, (SELECT coalesce(sum(greatest(coalesce(cardinality(positions), 0), 1)), 0)::int " +
            $"FROM unnest(tsv)) FROM {table} ORDER BY id");
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
            rows.Add((reader.GetString(0), reader.GetInt32(1), reader.GetInt32(2)));
        return rows;
    }

    private static async Task ExecuteAsync(NpgsqlDataSource dataSource, string sql)
    {
        await using var command = dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }
}
