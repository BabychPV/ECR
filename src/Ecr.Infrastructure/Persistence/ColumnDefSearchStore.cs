// src/Ecr.Infrastructure/Persistence/ColumnDefSearchStore.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Implementation of <see cref="IColumnDefSearchStore"/> over <see cref="EcrDbContext"/>.</summary>
/// <remarks>
/// ⚠ <c>HeaderL10n</c> is stored via <c>HasConversion</c> in
/// <c>nvarchar(max)</c> JSON (<c>TemplateStructureConfiguration.cs</c>): LINQ
/// an operation over it in <c>WHERE</c> is not translated, so the header is narrowed by
/// <c>LIKE</c> over the raw JSON text (an identifier subquery), while the exact
/// check "the substring is in the VALUE, not in the language key" remains in memory.
///
/// ⛔ F-03 (the fourth UX round): until then the filter ran AFTER <c>Take(5000)</c> by
/// code alphabet, i.e. the search saw only the first 5000 columns of the database. On the stand there are
/// 5991 of them, and <c>EMISSION</c> gave <c>[]</c>: the column could not be bound from
/// the interface. Now the limit is applied AFTER the filter in SQL.
/// </remarks>
public sealed class ColumnDefSearchStore(EcrDbContext db) : IColumnDefSearchStore
{
    /// <summary>The escape character of the <c>LIKE</c> pattern.</summary>
    /// <remarks>
    /// ⚠ Not <c>\</c>: the escaped JSON itself carries backslashes
    /// (<c>Е</c>), and they must remain ordinary pattern characters.
    /// </remarks>
    private const char LikeEscape = '!';

    /// <summary>The ceiling of candidates considered at all before the in-memory filter.</summary>
    private const int MaxScanned = 5000;

    /// <summary>The result ceiling if the caller did not set its own (or set an invalid one).</summary>
    private const int DefaultLimit = 50;

    /// <summary>The absolute result ceiling regardless of what the caller asked for.</summary>
    private const int MaxLimit = 200;

    /// <inheritdoc />
    public async Task<ColumnDefSearchPage> SearchAsync(
        string? query, int limit, CancellationToken ct)
    {
        var take = limit is > 0 and <= MaxLimit ? limit : DefaultLimit;
        var trimmed = query?.Trim();

        var columns = db.ColumnDefs.AsNoTracking().Where(c => !c.IsDeleted);

        if (!string.IsNullOrEmpty(trimmed))
        {
            var codeLike = "%" + EscapeLike(trimmed) + "%";

            // ⚠ Two header patterns: as written (rows inserted by the seed SQL
            // are stored unescaped) and as written by `LocalizedText.ToJson`
            // (`System.Text.Json` escapes non-ASCII as `\uXXXX`). `:"%` in front is there
            // so that the substring is searched after the first value, not in the language key
            // (`"en"` is in every row).
            var rawLike = "%:\"%" + EscapeLike(trimmed) + "%";
            var jsonLike = "%:\"%" + EscapeLike(JsonText(trimmed)) + "%";

            var headerIds = db.Database.SqlQuery<int>($"""
                SELECT c.Id AS Value
                  FROM cfg.ColumnDef AS c
                 WHERE c.IsDeleted = 0
                   AND (c.HeaderL10n LIKE {rawLike} ESCAPE '!' OR c.HeaderL10n LIKE {jsonLike} ESCAPE '!')
                """);

            columns = columns.Where(c =>
                EF.Functions.Like(c.Code, codeLike, LikeEscape.ToString()) || headerIds.Contains(c.Id));
        }

        var candidates = await (
            from column in columns
            join table in db.TableDefs.AsNoTracking() on column.TableDefId equals table.Id
            join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
            orderby column.Code, column.Id
            select new
            {
                Column = column,
                TableCode = table.Code,
                sheet.Id,
                SheetCode = sheet.Code,
                sheet.TemplateVersionId,
            })
            // Without a text there is nothing to filter after the read, so nothing more is read than is shown.
            .Take(string.IsNullOrEmpty(trimmed) ? take + 1 : MaxScanned + 1)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var matched = string.IsNullOrEmpty(trimmed)
            ? candidates
            : candidates.Where(c =>
                c.Column.Code.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
                || c.Column.HeaderL10n.Values.Values.Any(
                    v => v.Contains(trimmed, StringComparison.OrdinalIgnoreCase)));

        var found = matched.Take(take + 1).ToList();
        return new ColumnDefSearchPage([.. found
            .Take(take)
            .Select(c => new ColumnDefSearchResult(
                c.Column.Id, c.Column.Code, c.Column.HeaderL10n,
                c.Column.TableDefId, c.TableCode, c.Id, c.SheetCode, c.TemplateVersionId))],
            ListPart.Open(Math.Min(found.Count, take), found.Count > take || candidates.Count > MaxScanned));
    }

    /// <summary>Escapes the <c>LIKE</c> metacharacters (<c>%</c>, <c>_</c>, <c>[</c>, <c>!</c> itself).</summary>
    private static string EscapeLike(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);

        foreach (var ch in value)
        {
            if (ch is '%' or '_' or '[' or LikeEscape)
            {
                builder.Append(LikeEscape);
            }

            builder.Append(ch);
        }

        return builder.ToString();
    }

    /// <summary>The string as <c>LocalizedText.ToJson</c> writes it, without quotes.</summary>
    private static string JsonText(string value)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(value);
        return json[1..^1];
    }
}
