using LabelPrintCounter.Core.Abstractions;
using LabelPrintCounter.Core.Models;
using Microsoft.Data.Sqlite;

namespace LabelPrintCounter.Windows.Persistence;

public sealed class SqliteCategoryRuleRepository : ICategoryRuleRepository
{
    private readonly SqliteConnectionFactory _factory;

    public SqliteCategoryRuleRepository(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public async Task<IReadOnlyList<CategoryRule>> GetAllAsync(CancellationToken cancellationToken)
    {
        await using var connection = _factory.Open();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, category, keyword, priority, enabled, created_at_utc, updated_at_utc
            FROM category_rules
            ORDER BY priority, id;
            """;
        var result = new List<CategoryRule>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            result.Add(new CategoryRule
            {
                Id = reader.GetInt64(0),
                Category = reader.GetString(1),
                Keyword = reader.GetString(2),
                Priority = reader.GetInt32(3),
                Enabled = reader.GetInt64(4) != 0,
                CreatedAtUtc = UtcTime.Parse(reader.GetString(5)),
                UpdatedAtUtc = UtcTime.Parse(reader.GetString(6)),
            });
        }

        return result;
    }

    public async Task ReplaceAllAsync(IReadOnlyList<CategoryRule> rules, CancellationToken cancellationToken)
    {
        await using var connection = _factory.Open();
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var delete = connection.CreateCommand())
        {
            delete.Transaction = (SqliteTransaction)transaction;
            delete.CommandText = "DELETE FROM category_rules;";
            await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var now = UtcTime.Format(DateTime.UtcNow);
        foreach (var rule in rules)
        {
            var category = (rule.Category ?? string.Empty).Trim();
            var keyword = (rule.Keyword ?? string.Empty).Trim();
            if (category.Length == 0 || keyword.Length == 0)
            {
                continue;
            }

            await using var insert = connection.CreateCommand();
            insert.Transaction = (SqliteTransaction)transaction;
            insert.CommandText = """
                INSERT INTO category_rules (category, keyword, priority, enabled, created_at_utc, updated_at_utc)
                VALUES ($category, $keyword, $priority, $enabled, $created, $updated);
                SELECT last_insert_rowid();
                """;
            insert.Parameters.AddWithValue("$category", category);
            insert.Parameters.AddWithValue("$keyword", keyword);
            insert.Parameters.AddWithValue("$priority", rule.Priority);
            insert.Parameters.AddWithValue("$enabled", rule.Enabled ? 1 : 0);
            insert.Parameters.AddWithValue("$created", rule.CreatedAtUtc == default ? now : UtcTime.Format(rule.CreatedAtUtc));
            insert.Parameters.AddWithValue("$updated", now);
            var id = Convert.ToInt64(await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false));
            rule.Id = id;
            rule.Category = category;
            rule.Keyword = keyword;
            rule.UpdatedAtUtc = UtcTime.Parse(now);
            if (rule.CreatedAtUtc == default)
            {
                rule.CreatedAtUtc = UtcTime.Parse(now);
            }
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
