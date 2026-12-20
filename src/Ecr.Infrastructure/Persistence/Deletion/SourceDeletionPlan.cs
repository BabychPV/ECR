// src/Ecr.Infrastructure/Persistence/Deletion/SourceDeletionPlan.cs
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.External;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Ecr.Infrastructure.Persistence.Deletion;

/// <summary>Крок стирання: одна таблиця, умова; <see cref="SetNullColumn"/> — відчепити (UPDATE … SET NULL), а не стерти.</summary>
/// <param name="Table">Таблиця <c>schema.name</c>.</param>
/// <param name="Predicate">Умова WHERE (параметри <c>@d</c>, <c>@e</c>, <c>@s</c> — JSON-масиви ідентифікаторів).</param>
/// <param name="SetNullColumn">Колонка, яку обнулити, або <see langword="null"/> для DELETE.</param>
public sealed record SourcePurgeTableStep(string Table, string Predicate, string? SetNullColumn)
{
    /// <summary>Таблиця в лапках SQL.</summary>
    public string Quoted => SourceDeletionPlan.Quote(Table);
}

/// <summary>
/// ✎ integ-source-delete-cascade (DESIGN §4): план стирання з моделі EF — БЕЗ імен таблиць і кодів у правилах. Корені —
/// <see cref="DataSource"/> (<c>@d</c>), <see cref="SourceEntity"/> (<c>@e</c>), <see cref="CalcSubject"/> (<c>@s</c>); далі
/// кожен FK з іншої таблиці на вже охоплену — стерти залежні рядки (і обов'язковий, і необов'язковий FK: рядок, що посилається
/// на стерте, теж стирається), і «логічні» залежні без FK за угодою імені колонки <c>&lt;Корінь&gt;Id</c>. Обнулюються лише
/// самопосилання (рядок не стирає сусіда своєї ж таблиці) — перед стиранням своєї таблиці. Порядок — залежні раніше за батьків
/// (обхід у глибину). ✎ L-рев'ю #1300 LOW: попередній опис («необов'язковий FK — обнулити») не відповідав коду.
/// </summary>
/// <remarks>⚠ Цикл між різними таблицями плану не розв'язується — <see cref="Build"/> падає (сторож <c>SourceDeletionPlanTests</c>).</remarks>
public sealed class SourceDeletionPlan
{
    private static readonly (Type Clr, string Param)[] Roots =
        [(typeof(DataSource), "@d"), (typeof(SourceEntity), "@e"), (typeof(CalcSubject), "@s")];

    private SourceDeletionPlan(IReadOnlyList<SourcePurgeTableStep> steps) => Steps = steps;

    /// <summary>Кроки в порядку виконання.</summary>
    public IReadOnlyList<SourcePurgeTableStep> Steps { get; }

    /// <summary>Таблиці, які стираються (без кроків «обнулити»).</summary>
    public IEnumerable<SourcePurgeTableStep> Deletes => Steps.Where(s => s.SetNullColumn is null);

    /// <summary>Будує план з моделі.</summary>
    /// <param name="model">Модель EF.</param>
    public static SourceDeletionPlan Build(IModel model)
    {
        ArgumentNullException.ThrowIfNull(model);

        var tables = new Dictionary<string, Node>(StringComparer.Ordinal);
        foreach (var type in model.GetEntityTypes())
        {
            if (TableOf(type) is not { } table)
            {
                continue;
            }

            if (!tables.TryGetValue(table, out var node))
            {
                tables[table] = node = new Node(table);
            }

            node.Types.Add(type);
        }

        var rootTables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (clr, param) in Roots)
        {
            var table = TableOf(model.FindEntityType(clr)!)!;
            rootTables[table] = param;
        }

        // Ребра «залежний → батько»: FK і логічні (колонка <Корінь>Id без FK).
        var edges = new List<Edge>();
        foreach (var node in tables.Values)
        {
            foreach (var type in node.Types)
            {
                foreach (var fk in type.GetForeignKeys())
                {
                    // Розщеплення таблиці (власний тип у тій самій таблиці, спільний ключ) — не залежність.
                    if (TableOf(fk.PrincipalEntityType) is not { } principal
                        || (principal == node.Table && fk.Properties.All(p => p.IsPrimaryKey())))
                    {
                        continue;
                    }

                    // Самопосилання обнулюються (рядок не стирає сусіда); решта FK — і обов'язкові, і необов'язкові — стирання
                    // залежних рядків (Nullable ребра означає «обнулити», а не «FK допускає NULL»).
                    edges.Add(new Edge(
                        node.Table, string.Join(',', fk.Properties.Select(ColumnOf)), principal,
                        string.Join(',', fk.PrincipalKey.Properties.Select(ColumnOf)), Nullable: principal == node.Table));
                }

                foreach (var (clr, _) in Roots)
                {
                    var rootType = model.FindEntityType(clr)!;
                    if (type.FindProperty(clr.Name + "Id") is { } logical
                        && !logical.GetContainingForeignKeys().Any()
                        && TableOf(rootType) is { } rootTable
                        && !string.Equals(rootTable, node.Table, StringComparison.Ordinal))
                    {
                        edges.Add(new Edge(node.Table, ColumnOf(logical), rootTable, "Id", Nullable: false));
                    }
                }
            }
        }

        edges = [.. edges.Distinct()];

        // Охоплення: корені + усе, що обов'язково залежить від охопленого.
        var covered = new HashSet<string>(rootTables.Keys, StringComparer.Ordinal);
        bool grown;
        do
        {
            grown = false;
            foreach (var e in edges)
            {
                if (!e.Nullable && covered.Contains(e.Principal) && covered.Add(e.Dependent))
                {
                    grown = true;
                }
            }
        }
        while (grown);

        string Predicate(string table, HashSet<string> stack)
        {
            if (rootTables.TryGetValue(table, out var param))
            {
                return $"[Id] IN (SELECT CAST([value] AS int) FROM OPENJSON({param}))";
            }

            if (!stack.Add(table))
            {
                throw new InvalidOperationException($"Deletion plan: cycle through {table}.");
            }

            var parts = edges
                .Where(e => !e.Nullable && e.Dependent == table && e.Principal != table && covered.Contains(e.Principal))
                .Select(e => Match(e, table, stack))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            stack.Remove(table);
            return parts.Count == 1 ? parts[0] : "(" + string.Join(" OR ", parts) + ")";
        }

        // Складений FK — EXISTS з повною кваліфікацією (без псевдонімів, тож вкладені умови теж знаходять свої таблиці).
        string Match(Edge e, string table, HashSet<string> stack)
        {
            if (!e.Column.Contains(',', StringComparison.Ordinal))
            {
                return $"[{e.Column}] IN ({Select(e, stack)})";
            }

            var columns = e.Column.Split(',');
            var keys = e.PrincipalColumn.Split(',');
            var on = string.Join(" AND ", columns.Select((c, i) => $"{Quote(e.Principal)}.[{keys[i]}] = {Quote(table)}.[{c}]"));
            return $"EXISTS (SELECT 1 FROM {Quote(e.Principal)} WHERE {on} AND {Predicate(e.Principal, stack)})";
        }

        string Select(Edge e, HashSet<string> stack)
            => rootTables.TryGetValue(e.Principal, out var param) && e.PrincipalColumn == "Id"
                ? $"SELECT CAST([value] AS int) FROM OPENJSON({param})"
                : $"SELECT [{e.PrincipalColumn}] FROM {Quote(e.Principal)} WHERE {Predicate(e.Principal, stack)}";

        // Порядок: обхід у глибину — спершу всі, хто посилається на таблицю (і обов'язково, і через «обнулити»).
        var steps = new List<SourcePurgeTableStep>();
        var done = new HashSet<string>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);

        void Visit(string table)
        {
            if (done.Contains(table))
            {
                return;
            }

            if (!visiting.Add(table))
            {
                throw new InvalidOperationException($"Deletion plan: cycle between tables through {table}.");
            }

            foreach (var e in edges.Where(e => e.Principal == table && e.Dependent != table && covered.Contains(e.Dependent)))
            {
                Visit(e.Dependent);
            }

            var predicate = Predicate(table, new HashSet<string>(StringComparer.Ordinal));

            // Необов'язкові посилання на цю таблицю (і самопосилання) — обнулити до стирання.
            foreach (var e in edges.Where(e => e.Principal == table && (e.Nullable || e.Dependent == table)))
            {
                var target = e.Dependent == table
                    ? $"SELECT [{e.PrincipalColumn}] FROM {Quote(table)} WHERE {predicate}"
                    : Select(e, new HashSet<string>(StringComparer.Ordinal));
                steps.Add(new SourcePurgeTableStep(e.Dependent, $"[{e.Column}] IN ({target})", e.Column));
            }

            steps.Add(new SourcePurgeTableStep(table, predicate, null));
            visiting.Remove(table);
            done.Add(table);
        }

        foreach (var root in rootTables.Keys.Reverse())
        {
            Visit(root);
        }

        foreach (var table in covered.Order(StringComparer.Ordinal))
        {
            Visit(table);
        }

        return new SourceDeletionPlan(steps);
    }

    /// <summary>Колонки таблиці (усіх типів моделі, що на неї лягають).</summary>
    /// <param name="model">Модель EF.</param>
    /// <param name="table">Таблиця <c>schema.name</c>.</param>
    public static IReadOnlySet<string> ColumnsOf(IModel model, string table)
    {
        ArgumentNullException.ThrowIfNull(model);
        var columns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in model.GetEntityTypes().Where(t => TableOf(t) == table))
        {
            foreach (var property in type.GetProperties())
            {
                columns.Add(ColumnOf(property));
            }
        }

        return columns;
    }

    /// <summary><c>schema.name</c> → <c>[schema].[name]</c>.</summary>
    /// <param name="table">Таблиця.</param>
    public static string Quote(string table)
    {
        ArgumentNullException.ThrowIfNull(table);
        var dot = table.IndexOf('.', StringComparison.Ordinal);
        return $"[{table[..dot]}].[{table[(dot + 1)..]}]";
    }

    private static string? TableOf(IReadOnlyEntityType type)
        => type.GetTableName() is { } name && type.GetViewName() is null && type.GetSqlQuery() is null && type.GetFunctionName() is null
            ? $"{type.GetSchema() ?? "dbo"}.{name}"
            : null;

    private static string ColumnOf(IReadOnlyProperty property)
        => property.GetColumnName(StoreObjectIdentifier.Table(property.DeclaringType.GetTableName()!, property.DeclaringType.GetSchema()))
           ?? property.Name;

    private sealed record Edge(string Dependent, string Column, string Principal, string PrincipalColumn, bool Nullable);

    private sealed class Node(string table)
    {
        public string Table { get; } = table;

        public List<IEntityType> Types { get; } = [];
    }
}
