using System.Data;
using System.Globalization;
using System.Text;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Errors;
using Microsoft.Data.SqlClient;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Audit log cursor position: the full ordering key, not just <c>Id</c>.</summary>
/// <param name="At">The <c>ChangedAt</c> moment of the last page row (UTC).</param>
/// <param name="Id">Its <c>Id</c> — the final component of any ordering.</param>
/// <param name="UserId">Author (0 — system/none); used by the "By user" orderings.</param>
/// <param name="Name">The author name key (empty string — no name); the "By user" orderings.</param>
internal readonly record struct AuditPosition(DateTime At, long Id, int UserId, string Name);

/// <summary>
/// Reading the audit log cursor (format — <see cref="AuditCursorCodec"/>): a cursor of another ordering is rejected.
/// </summary>
/// <remarks>
/// ⛔ A cursor of another ordering is not "the start of the list" but a <c>422 auditCursorSortMismatch</c> refusal: page 3
/// of ordering A is not page 3 of ordering B, and silently reading from a foreign position would give gaps and duplicates.
/// ⚠ A corrupted or old cursor is, as before, the start of the list.
/// </remarks>
internal static class AuditCursor
{
    public static string Encode(AuditSort sort, DateTime at, long id, int userId, string? name)
        => AuditCursorCodec.Encode(sort, at, id, userId, name);

    public static AuditPosition? Decode(string? cursor, AuditSort expected)
    {
        if (AuditCursorCodec.TryDecode(cursor) is not { } decoded)
        {
            return null;
        }

        if (decoded.Sort != expected)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                "Курсор належить іншому порядку сортування: почніть з першої сторінки.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.auditCursorSortMismatch" });
        }

        return new AuditPosition(decoded.At, decoded.Id, decoded.UserId, decoded.Name);
    }
}
/// <summary>
/// Ordering and cursor predicate of the audit log pages (one code for all tabs).
/// </summary>
/// <remarks>
/// ⚠ "By time" follows the table's clustered key <c>(ChangedAt, Id)</c> — a forward/backward index walk without
/// sorting the window. "By user" sorts the window (Top-N sort): the key is the author name from <c>sec.User</c> (a scalar
/// subquery by PK, a missing author — an empty string), then <c>UserId</c>, the moment and <c>Id</c>; the cost is reading the
/// window (up to 92 days), not the size of the log.
/// </remarks>
internal static class AuditPaging
{
    internal static bool ByUser(AuditSort sort) => sort is AuditSort.UserAsc or AuditSort.UserDesc;

    internal static bool Descending(AuditSort sort) => sort is AuditSort.ChangedAtDesc or AuditSort.UserDesc;

    /// <summary>The author name key for a table where the author column is called <paramref name="userColumn"/>.</summary>
    internal static string NameExpr(string userColumn)
        => $"ISNULL((SELECT usr.DisplayName FROM sec.[User] AS usr WHERE usr.Id = {userColumn}), N'')";

    /// <summary>The "strictly after the position" predicate in the <paramref name="sort"/> ordering; starts with <c>AND</c>.</summary>
    internal static string Keyset(AuditSort sort, string at, string id, string userColumn, string userKey)
    {
        var cmp = Descending(sort) ? "<" : ">";
        if (!ByUser(sort))
        {
            return $"\n                   AND {at} {cmp}= @afterAt AND ({at} {cmp} @afterAt OR {id} {cmp} @afterId)";
        }

        var name = NameExpr(userColumn);

        return $"\n                   AND ({name} {cmp} @afterName OR ({name} = @afterName AND ({userKey} {cmp} @afterUser"
               + $" OR ({userKey} = @afterUser AND ({at} {cmp} @afterAt OR ({at} = @afterAt AND {id} {cmp} @afterId))))))";
    }

    /// <summary>Adds the cursor parameters (<c>@afterAt/@afterId/@afterUser/@afterName</c>) to the command.</summary>
    internal static void AddPosition(SqlCommand command, AuditSort sort, AuditPosition position)
    {
        var moment = command.Parameters.Add("@afterAt", SqlDbType.DateTime2);
        moment.Scale = 3;
        moment.Value = position.At;
        command.Parameters.Add("@afterId", SqlDbType.BigInt).Value = position.Id;

        if (ByUser(sort))
        {
            command.Parameters.Add("@afterUser", SqlDbType.Int).Value = position.UserId;
            command.Parameters.Add("@afterName", SqlDbType.NVarChar, 400).Value = position.Name;
        }
    }

    /// <summary>ORDER BY over the table itself (without an alias).</summary>
    internal static string Order(AuditSort sort, string at, string id, string userColumn, string userKey)
    {
        var dir = Descending(sort) ? " DESC" : string.Empty;

        return ByUser(sort)
            ? $"{NameExpr(userColumn)}{dir}, {userKey}{dir}, {at}{dir}, {id}{dir}"
            : $"{at}{dir}, {id}{dir}";
    }

    /// <summary>ORDER BY of the outer query: page rows with the alias <paramref name="alias"/> and the joined <c>u</c>.</summary>
    internal static string OuterOrder(AuditSort sort, string alias, string at, string id, string userColumn, string userKey)
    {
        var dir = Descending(sort) ? " DESC" : string.Empty;

        return ByUser(sort)
            ? $"ISNULL(u.DisplayName, N''){dir}, {userKey.Replace(userColumn, alias + "." + userColumn, StringComparison.Ordinal)}{dir}, {alias}.{at}{dir}, {alias}.{id}{dir}"
            : $"{alias}.{at}{dir}, {alias}.{id}{dir}";
    }

    /// <summary>
    /// Page query hint: for the "by user" orderings — `OPTION (RECOMPILE)`.
    /// </summary>
    /// <remarks>
    /// ⛔ With a parametric `TOP (@take)` the engine does not see a Top-N sort and sorts the whole window: measured ~14.7 s CPU
    /// on 3 million rows versus ~1.4 s with a literal `TOP (101)`. `RECOMPILE` embeds the `@take` value into the plan. For the "by time"
    /// orderings (a seek on the clustered key) the hint is not needed, and they stay with the cached plan.
    /// </remarks>
    internal static string Hint(string outerOrder)
        => outerOrder.Contains("DisplayName", StringComparison.Ordinal) ? "\n OPTION (RECOMPILE)" : string.Empty;

    /// <summary>
    /// The text of a page's `SELECT TOP (@take)` over the log table.
    /// </summary>
    /// <remarks>
    /// ⚠ "By time" — an ordinary `TOP` on the clustered key (as it was). "By user" sorts the WINDOW, and sorting
    /// wide rows (values up to 1000 characters, JSON) is expensive — measured ~20 s CPU on 3 million rows versus ~1.4 s for
    /// a narrow key. So the inner `TOP` sorts only the key `(moment, Id)`, and the columns are fetched by a join
    /// on the primary key — only for `@take` rows.
    /// </remarks>
    internal static string TopPage(
        string columns, string table, string where, string order,
        string at = "ChangedAt", string id = "Id", string userColumn = "ChangedByUserId")
    {
        var name = NameExpr(userColumn);
        if (!order.Contains(name, StringComparison.Ordinal))
        {
            return $"SELECT TOP (@take) {columns}\n  FROM {table}\n WHERE {where}\n ORDER BY {order}";
        }

        // ⚠ The author name is computed ONCE per row (CROSS APPLY), not in every place of the cursor predicate: a scalar
        // subquery computed three times on 3 million rows gave ~22 s CPU on a deep page.
        return $"SELECT TOP (@take) {columns}\n"
               + $"  FROM {table} AS t\n"
               + $" INNER JOIN (SELECT TOP (@take) i.{at} AS KAt, i.{id} AS KId FROM {table} AS i\n"
               + $"             CROSS APPLY (SELECT ISNULL(MAX(usr.DisplayName), N'') AS SortName FROM sec.[User] AS usr WHERE usr.Id = i.{userColumn}) AS nm\n"
               + $"             WHERE {where.Replace(name, "nm.SortName", StringComparison.Ordinal)}\n"
               + $"             ORDER BY {order.Replace(name, "nm.SortName", StringComparison.Ordinal)}) AS k ON t.{at} = k.KAt AND t.{id} = k.KId\n"
               + $" ORDER BY {order}";
    }
    /// <summary>
    /// The query window narrowed by the cursor position (only the "by time" orderings).
    /// </summary>
    /// <remarks>
    /// ⛔ Two lower (or upper) bounds in one WHERE — `ChangedAt &gt;= @from AND ChangedAt &gt;= @afterAt` — the engine does not
    /// merge into one: the seek goes by the first, the second becomes a residual predicate, and a deep page read the whole log from
    /// the window start to the cursor (measured: 17 thousand page reads versus 37 on 3 million rows). So the window is NARROWED in the
    /// parameters: ascending, the lower bound is no earlier than the cursor, descending, the upper bound is no later than the cursor moment
    /// (+1 ms, because the upper bound is exclusive and the cursor predicate is `&lt;=`). Rows outside the narrowed window the cursor would cut off anyway.
    /// </remarks>
    internal static (DateTime From, DateTime To) Window(AuditSort sort, DateTime from, DateTime to, AuditPosition? after)
    {
        if (after is not { } position || ByUser(sort))
        {
            return (from, to);
        }

        return Descending(sort)
            ? (from, position.At.AddMilliseconds(1) < to ? position.At.AddMilliseconds(1) : to)
            : (position.At > from ? position.At : from, to);
    }

    /// <summary>Composes the WHERE from the window and the cursor predicate.</summary>
    internal static void AppendKeyset(
        StringBuilder where, AuditSort sort, AuditPosition? after, SqlCommand command,
        string at, string id, string userColumn, string userKey)
    {
        if (after is not { } position)
        {
            return;
        }

        where.Append(Keyset(sort, at, id, userColumn, userKey));
        AddPosition(command, sort, position);
    }
}
