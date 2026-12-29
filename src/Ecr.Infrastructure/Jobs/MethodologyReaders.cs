// src/Ecr.Infrastructure/Jobs/MethodologyReaders.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations.Scripting;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Columns that got a new value, by the names a script reads them under.</summary>
internal sealed class ChangedNames
{
    /// <summary>Names read as they are: a common column of the year, or any column of the month whose numbers are asked for.</summary>
    public HashSet<string> Codes { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Names of month columns: only a script that reads them for another month counts.</summary>
    public HashSet<string> MonthBases { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The changed month columns by their code: a script that names one takes it in every month it is calculated in
    /// (<see cref="MonthColumnReads"/>).
    /// </summary>
    internal Dictionary<string, MonthColumn> MonthCodes { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A month column of a template version.</summary>
    /// <param name="Version">Template version; <c>null</c> - columns of two months have the code.</param>
    /// <param name="Month">Its month.</param>
    internal readonly record struct MonthColumn(TemplateVersionSnapshot? Version, byte Month)
    {
        /// <summary>Whether the number of a methodology that fills the column counts in another month than this one.</summary>
        /// <param name="filledColumnDefId">Column the methodology fills.</param>
        /// <param name="outputs">Codes of its outputs.</param>
        /// <param name="takenByAnother">Another methodology depends on it.</param>
        /// <param name="hasCopy">The document has a copy of the sheet of the column.</param>
        public bool IsTakenBy(int filledColumnDefId, IReadOnlySet<string> outputs, bool takenByAnother, bool hasCopy)
            => Version is not { } version
               || !version.ColumnsById.TryGetValue(filledColumnDefId, out var filled)
               || MonthColumnReads.MonthOf(filled) != Month
               || MonthColumnReads.TakesInOtherMonth(
                   Month,
                   MonthColumnReads.OnlyMonthOf(
                       filled, version.ColumnsById.Values.Where(c => c.TableDefId == filled.TableDefId), outputs, takenByAnother,
                       version.YearLayout && !hasCopy));
    }

    /// <summary>Stands for every column of a table.</summary>
    public const string AnyColumn = "*";

    /// <summary>
    /// The changed columns by the code of their table, by code and by the names of month columns: a script may read them from another table
    /// (<c>calc.MethodologyReadTable</c>).
    /// </summary>
    private readonly Dictionary<string, HashSet<string>> _tables = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Adds changed columns of a table that a script may read by its name.</summary>
    /// <param name="tableCode">Code of the table.</param>
    /// <param name="columns">Codes and names of month columns; <see cref="AnyColumn"/> for all.</param>
    public void AddTable(string tableCode, IEnumerable<string> columns)
    {
        if (!_tables.TryGetValue(tableCode, out var known))
        {
            _tables[tableCode] = known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        known.UnionWith(columns);
    }

    /// <summary>F338.1: whether a script that reads the table by name may read one of the changed columns.</summary>
    /// <param name="tableCode">Code of the table.</param>
    /// <param name="read">The columns it takes from the table; <c>null</c> - not known, so any.</param>
    public bool IsReadFrom(string tableCode, IReadOnlySet<string>? read)
        => _tables.TryGetValue(tableCode, out var changed) && (read is null || changed.Contains(AnyColumn) || changed.Overlaps(read));

    /// <summary>
    /// The changed month columns by the code of their table, for the scripts that read it by name: only in the months that take the changed one
    /// (<see cref="MethodologyReaders.OfTablesIn"/>). By month, not by code: in another version of the template the code may be another month.
    /// </summary>
    private readonly Dictionary<string, Dictionary<byte, TableMonth>> _monthsOfTables = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The columns with a default, in the tables of the changed month columns: a new row has it, and nothing is written about it. By month as well; the common
    /// ones, which have none, are under <see cref="NoMonth"/>.
    /// </summary>
    private readonly Dictionary<string, Dictionary<byte, TableMonth>> _defaultsOfTables = new(StringComparer.OrdinalIgnoreCase);

    private const byte NoMonth = 0;

    /// <param name="Codes">Codes of the changed columns of one month.</param>
    /// <param name="Names">Names a script gives them with the month.</param>
    private sealed record TableMonth(HashSet<string> Codes, HashSet<string> Names);

    /// <summary>A month column changed that a script may read by the name of its table.</summary>
    public bool HasMonthsOfTables => _monthsOfTables.Count > 0;

    /// <summary>A month column of the table changed.</summary>
    /// <param name="tableCode">Code of the table.</param>
    public bool HasMonthsOf(string tableCode) => _monthsOfTables.ContainsKey(tableCode);

    /// <summary>Whether a script that is calculated in a month may take one of the changed month columns from the table.</summary>
    /// <param name="tableCode">Code of the table.</param>
    /// <param name="read">The columns it takes from the table; <c>null</c> - an added or deleted row changes its number whatever is in it.</param>
    /// <param name="named">The columns its text names; <c>null</c> - not known, so any.</param>
    /// <param name="monthsOf">For which months it takes a column, by its name; <c>null</c> - not known, so any.</param>
    /// <param name="month">Month of the calculation.</param>
    /// <param name="newRow">The table got or lost a row after the month was calculated.</param>
    public bool IsReadFromIn(
        string tableCode, IReadOnlySet<string>? read, IReadOnlySet<string>? named, Func<string, MonthIndexes?> monthsOf, int month, bool newRow)
    {
        if (!_monthsOfTables.TryGetValue(tableCode, out var changed))
        {
            return false;
        }

        if ((read ?? (newRow ? null : named)) is not { } names)
        {
            return true;
        }

        return changed.Any(Takes)
               || (newRow && _defaultsOfTables.TryGetValue(tableCode, out var defaults) && defaults.Any(Takes));

        bool Takes(KeyValuePair<byte, TableMonth> columns)
            => columns.Value.Codes.Any(names.Contains)
               || columns.Value.Names.Any(n => names.Contains(n) && monthsOf(n)?.MayRead(columns.Key, month) != false);
    }

    /// <summary>
    /// A script whose reads are not recorded counts as reading the month columns of other months too. For results of a run: they change rarely,
    /// and the months it names get a pass. An edit doesn't set it, or every edit of a month would touch the whole year.
    /// </summary>
    public bool UnknownReadsMonths { get; init; }

    /// <summary>Nothing changed that a script could read.</summary>
    public bool IsEmpty => Codes.Count == 0 && MonthBases.Count == 0 && MonthCodes.Count == 0;

    /// <summary>
    /// Adds the names of other changed columns. Not the month columns of tables: which months take them is asked column by column
    /// (<see cref="MethodologyReaders.OfTablesIn"/>).
    /// </summary>
    /// <param name="other">Their names.</param>
    public void Add(ChangedNames other)
    {
        Codes.UnionWith(other.Codes);
        MonthBases.UnionWith(other.MonthBases);
        foreach (var (table, columns) in other._tables)
        {
            AddTable(table, columns);
        }

        foreach (var (code, column) in other.MonthCodes)
        {
            AddMonthCode(code, column);
        }
    }

    private void AddMonthCode(string code, MonthColumn column)
        => MonthCodes[code] = MonthCodes.TryGetValue(code, out var known) && known.Month != column.Month ? default : column;

    /// <summary>Adds a column that a script reads by its own code.</summary>
    /// <param name="snapshot">Template version of the column.</param>
    /// <param name="column">Column.</param>
    public void AddCode(TemplateVersionSnapshot snapshot, ColumnDef column)
    {
        Codes.Add(column.Code);
        AddTableOf(snapshot, column);
    }

    private static void AddMonthOfTable(
        Dictionary<string, Dictionary<byte, TableMonth>> tables, string table, byte month, string code, IEnumerable<string> names)
    {
        if (!tables.TryGetValue(table, out var months))
        {
            tables[table] = months = [];
        }

        if (!months.TryGetValue(month, out var known))
        {
            months[month] = known = new TableMonth(new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase));
        }

        known.Codes.Add(code);
        known.Names.UnionWith(names);
    }

    private void AddTableOf(TemplateVersionSnapshot snapshot, ColumnDef column)
    {
        if (snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == column.TableDefId) is { } table)
        {
            AddTable(table.Code, [column.Code, .. MonthColumnNames.Of(snapshot, column.TableDefId).NamesOf(column)]);
        }
    }

    /// <summary>Adds a month column that a script reads for another month: by its name and the number of the month, or by its code.</summary>
    /// <param name="snapshot">Template version of the column.</param>
    /// <param name="column">Column.</param>
    /// <param name="byTable">
    /// A script that reads its table by name counts in every month; otherwise only in the months it takes this one for (<see cref="IsReadFromIn"/>).
    /// </param>
    public void AddMonth(TemplateVersionSnapshot snapshot, ColumnDef column, bool byTable)
    {
        MonthBases.UnionWith(MonthColumnNames.Of(snapshot, column.TableDefId).NamesOf(column));
        if (MonthColumnReads.MonthOf(column) is { } month)
        {
            AddMonthCode(column.Code, new MonthColumn(snapshot, month));
        }

        if (byTable)
        {
            AddTableOf(snapshot, column);
        }
        else if (MonthColumnReads.MonthOf(column) is { } number
                 && snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == column.TableDefId) is { } table)
        {
            var names = MonthColumnNames.Of(snapshot, column.TableDefId);
            AddMonthOfTable(_monthsOfTables, table.Code, number, column.Code, names.NamesOf(column));
            foreach (var other in snapshot.ColumnsById.Values.Where(c => c.TableDefId == column.TableDefId && !c.IsDeleted && !string.IsNullOrEmpty(c.DefaultValue)))
            {
                var ofMonth = MonthColumnReads.MonthOf(other);
                AddMonthOfTable(_defaultsOfTables, table.Code, ofMonth ?? NoMonth, other.Code, ofMonth is null ? [] : names.NamesOf(other));
            }
        }
    }
}

/// <summary>
/// Which methodologies of a document read a changed column. ONE rule for the automatic recalculation after an edit
/// (<see cref="EditAutoRecalculation"/>) and for the mark "out of date" (<see cref="ReaderMonthMarks"/>): what the first would
/// recalculate, the second marks, also when nothing is recalculated.
/// </summary>
/// <remarks>
/// Conservative: a version without a record of what it reads, one that reads anything, and one that is not a script read every common
/// column. For a month column only an explicit record counts, otherwise every edit of a month would touch the whole year. What an imported
/// library reads, the script reads. Of a table read by its name only the columns the text takes count (<see cref="MethodologyTableColumns"/>).
/// </remarks>
internal sealed class MethodologyReaders
{
    private sealed record Version(int Id, int MethodologyId, MethodologyEngine Engine);

    private readonly record struct Binding(int MethodologyId, int TableDefId, int ColumnDefId, bool HasCopy);

    /// <summary>A table of a document in a year, and whether the document has a copy of its sheet (<see cref="MonthColumnReads.CopiedSheets"/>).</summary>
    /// <param name="DocumentId">Document.</param>
    /// <param name="Year">Year.</param>
    /// <param name="TableDefId">Table.</param>
    /// <param name="HasCopy">The document has a copy of the sheet.</param>
    /// <param name="ByMonths">The project goes by months.</param>
    private sealed record TableOfDocument(long DocumentId, int Year, int TableDefId, bool HasCopy, bool ByMonths);

    /// <summary>
    /// The documents asked for, each with its year and the kind of its project. ⛔ First, and by their keys: joined later, the server read every document
    /// there is as soon as it took the documents for few (F351).
    /// </summary>
    private const string AskedSql =
        """
        DECLARE @asked TABLE (DocumentId bigint, [Year] int, ByMonths bit NOT NULL, PRIMARY KEY (DocumentId, [Year]));
        INSERT INTO @asked
        SELECT kd.Id, a.Y, CASE WHEN kp.PeriodKind = 0 THEN 1 ELSE 0 END
          FROM (SELECT DISTINCT D, Y FROM OPENJSON({0}) WITH (D bigint '$.d', Y int '$.y')) AS a
         INNER LOOP JOIN doc.Document AS kd WITH (FORCESEEK (PK_Document (Id))) ON kd.Id = a.D
         INNER LOOP JOIN doc.Project AS kp WITH (FORCESEEK (PK_Project (Id))) ON kp.Id = kd.ProjectId;
        """;

    /// <summary>
    /// The sheets of which a document has a copy. ⛔ Through the originals, by the two unique indexes: asked for by their document alone, the server
    /// may read the whole table. In the order the joins have to run.
    /// </summary>
    private const string CopiedSql =
        """
        DECLARE @copied TABLE (DocumentId bigint, SheetDefId int, PRIMARY KEY (DocumentId, SheetDefId));
        INSERT INTO @copied
        SELECT DISTINCT cs.DocumentId, cs.SheetDefId
          FROM (SELECT DISTINCT DocumentId FROM @asked) AS a
         INNER LOOP JOIN doc.DocumentSheet AS original WITH (FORCESEEK (UQ_DocumentSheet (DocumentId)))
            ON original.DocumentId = a.DocumentId AND original.CopyOfId IS NULL
         INNER LOOP JOIN doc.DocumentSheet AS cs WITH (FORCESEEK (UQ_DocumentSheet_Copy (CopyOfId)))
            ON cs.CopyOfId = original.Id AND cs.CopyOfId IS NOT NULL;
        """;

    /// <summary>
    /// Whether the document has a copy of the sheet, for a row <c>i</c> with a document and a table. ⛔ The two sheets by their keys: one sought by its code
    /// alone reads every sheet of every template version. The seeks are forced, whatever the statistics say.
    /// </summary>
    private const string HasCopySql =
        """
        CAST(CASE WHEN EXISTS (SELECT 1 FROM @copied AS cs
                                 JOIN cfg.SheetDef AS named WITH (FORCESEEK (PK_SheetDef (Id))) ON named.Id = cs.SheetDefId
                                 JOIN cfg.TableDef AS ct WITH (FORCESEEK (PK_TableDef (Id))) ON ct.Id = i.TableDefId
                                 JOIN cfg.SheetDef AS sheet WITH (FORCESEEK (PK_SheetDef (Id))) ON sheet.Id = ct.SheetDefId AND sheet.Code = named.Code
                                WHERE cs.DocumentId = i.DocumentId)
                  THEN 1 ELSE 0 END AS bit) AS HasCopy
        """;

    private readonly record struct Field(int VersionId, string Code, bool OtherMonths);

    private readonly List<Binding> _bindings;
    private readonly ILookup<int, Binding> _filled;
    private readonly List<Version> _versions;
    private readonly ILookup<int, Field> _fields;
    private readonly ILookup<int, string> _tables;
    private readonly Dictionary<int, ScriptTableTakes?> _tableColumns;

    /// <summary>The versions a version imports, those they import among them.</summary>
    private readonly ILookup<int, int> _imports;

    /// <summary>Stands for a library without a published version: nothing is recorded for it, so it may read anything.</summary>
    private const int UnknownLibrary = 0;

    /// <summary>The outputs, by methodology.</summary>
    private readonly Dictionary<int, HashSet<string>> _outputs;

    /// <summary>Methodologies another one depends on.</summary>
    private readonly HashSet<int> _taken;

    private const byte ReadTable = 0;
    private const byte Import = 1;
    private const byte Output = 2;
    private const byte Taken = 3;
    private const byte Text = 4;

    /// <summary>
    /// What is recorded of a version: a table it reads by its code, a methodology it imports, the code of an output, that another methodology
    /// depends on it, or, if it reads a table by its code, the hash of its text.
    /// </summary>
    private sealed record Recorded(byte Kind, int VersionId, string Code, int Library);

    private MethodologyReaders(
        List<Binding> bindings, List<Version> versions, List<Field> fields, List<Recorded> recorded, List<Version> libraries,
        Dictionary<int, ScriptTableTakes?> tableColumns)
    {
        _tableColumns = tableColumns;
        _bindings = bindings;
        _filled = bindings.ToLookup(b => b.MethodologyId);
        _versions = versions;
        _fields = fields.ToLookup(f => f.VersionId);
        _tables = recorded.Where(t => t.Kind == ReadTable).ToLookup(t => t.VersionId, t => t.Code);
        var versionsOf = libraries.ToLookup(v => v.MethodologyId, v => v.Id);
        _imports = recorded
            .Where(t => t.Kind == Import)
            .SelectMany(t => versionsOf[t.Library].DefaultIfEmpty(UnknownLibrary), (t, library) => (t.VersionId, library))
            .ToLookup(t => t.VersionId, t => t.library);
        var ofVersion = recorded.ToLookup(r => (r.Kind, r.VersionId), r => r.Code);
        _outputs = versions
            .GroupBy(v => v.MethodologyId)
            .ToDictionary(g => g.Key, g => g.SelectMany(v => ofVersion[(Output, v.Id)]).ToHashSet(StringComparer.OrdinalIgnoreCase));
        _taken = [.. versions.Where(v => ofVersion.Contains((Taken, v.Id))).Select(v => v.MethodologyId)];
    }

    /// <summary>
    /// The project of the document goes by months. In any other the year layout keeps nothing once a year: every period has its own copy (F245).
    /// </summary>
    public bool ByMonths { get; private set; } = true;

    /// <summary>Reads what the published methodologies bound to the tables of the document in the year read.</summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="year">Year.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<MethodologyReaders> LoadAsync(EcrDbContext db, long documentId, int year, CancellationToken ct)
        => (await LoadManyAsync(db, [(documentId, year)], ct).ConfigureAwait(false))[(documentId, year)];

    /// <summary>
    /// The same as <see cref="LoadAsync"/> for several documents: one command for their tables and one for the bindings. What the methodologies
    /// read is asked once for documents with the same tables and copies, so the commands grow with the versions of the templates, not with the documents.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="asked">Documents with their years, without repetition.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<Dictionary<(long DocumentId, int Year), MethodologyReaders>> LoadManyAsync(
        EcrDbContext db, List<(long DocumentId, int Year)> asked, CancellationToken ct)
    {
        // ⛔ None of the reads has a limit: a version or a field that is cut makes the months that read it look unaffected.
        // Three narrow reads instead of one nested EXISTS (versions x bindings x table instances of ALL documents of the
        // year). Nothing is cached: a binding or a version saved just before the edit counts.
        // The seek on (PeriodKey, DocumentId) is forced: left to itself the server may read the whole year of every document
        // and filter. 1..99 is every sequence a period key may have (PeriodKey.IsValid). The loop join also keeps the order of the
        // other joins as written. First the tables, each once, and only then the facts: a table has an instance in every month.
        var pairs = JsonSerializer.Serialize(asked.Select(a => new { d = a.DocumentId, y = a.Year }));
        var sequences = JsonSerializer.Serialize(Enumerable.Range(1, 99));
        var sql = $$"""
            {{AskedSql}}
            {{CopiedSql}}
            SELECT i.DocumentId, i.[Year], i.TableDefId, {{HasCopySql}}, i.ByMonths
              FROM (SELECT DISTINCT o.DocumentId, a.[Year], o.TableDefId, a.ByMonths
                      FROM @asked AS a
                     CROSS JOIN OPENJSON({1}) AS n
                     INNER LOOP JOIN doc.TableInstance AS o WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                        ON o.PeriodKey = a.[Year] * 100 + CAST(n.[value] AS int) AND o.DocumentId = a.DocumentId) AS i
            """;
        var tables = (await db.Database.SqlQueryRaw<TableOfDocument>(sql, pairs, sequences).ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(t => (t.DocumentId, t.Year));
        var tableDefIds = tables.SelectMany(t => t).Select(t => t.TableDefId).Distinct().ToList();
        var bindings = await BindingsOfAsync(db, tableDefIds, ct).ConfigureAwait(false);

        var result = new Dictionary<(long DocumentId, int Year), MethodologyReaders>();
        var ofTables = new Dictionary<string, MethodologyReaders>(StringComparer.Ordinal);
        foreach (var key in asked)
        {
            // ⛔ Not the tables alone: in a document with a copy of the sheet a month column counts in every month (MonthColumnReads.OnlyMonthOf).
            var own = OfDocument(bindings, tables[key]);
            var byMonths = tables[key].All(t => t.ByMonths);
            var same = $"{byMonths}:{string.Join(',', own.Select(b => (b.TableDefId, b.HasCopy)).Distinct().Order())}";
            if (!ofTables.TryGetValue(same, out var readers))
            {
                ofTables[same] = readers = await OfBindingsAsync(db, own, ct).ConfigureAwait(false);
                readers.ByMonths = byMonths;
            }

            result[key] = readers;
        }

        return result;
    }

    /// <summary>The bindings of the tables of a document, each with what the document has of its sheet.</summary>
    private static List<Binding> OfDocument(List<Binding> bindings, IEnumerable<TableOfDocument> tables)
    {
        var copies = tables.ToDictionary(t => t.TableDefId, t => t.HasCopy);
        return [.. bindings.Where(b => copies.ContainsKey(b.TableDefId)).Select(b => b with { HasCopy = copies[b.TableDefId] })];
    }

    private static async Task<List<Binding>> BindingsOfAsync(EcrDbContext db, List<int> tableDefIds, CancellationToken ct)
        => tableDefIds.Count == 0
            ? []
            : (await db.CalculationBindings
                .AsNoTracking()
                .Where(b => b.IsActive && tableDefIds.Contains(b.TableDefId))
                .Select(b => new { b.MethodologyId, b.TableDefId, b.ColumnDefId })
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false)).ConvertAll(b => new Binding(b.MethodologyId, b.TableDefId, b.ColumnDefId, HasCopy: false));

    private static async Task<MethodologyReaders> OfBindingsAsync(EcrDbContext db, List<Binding> bindings, CancellationToken ct)
    {
        if (bindings.Count == 0)
        {
            return new MethodologyReaders([], [], [], [], [], []);
        }

        var versions = await PublishedAsync(db, [.. bindings.Select(b => b.MethodologyId).Distinct()], ct).ConfigureAwait(false);

        var scripts = versions.Where(v => v.Engine == MethodologyEngine.Script).Select(v => v.Id).ToList();
        if (scripts.Count == 0)
        {
            return new MethodologyReaders(bindings, versions, [], [], [], []);
        }

        var fields = new List<Field>();
        var recorded = new List<Recorded>();
        var libraries = new List<Version>();
        var known = new HashSet<int>();
        while (scripts.Count > 0)
        {
            var ids = scripts;
            fields.AddRange((await IdPortions.ReadAsync(
                    ids,
                    portion => db.MethodologyReadFields
                        .AsNoTracking()
                        .Where(f => portion.Contains(f.MethodologyVersionId))
                        .Select(f => new { f.MethodologyVersionId, f.FieldCode, f.OtherMonths }),
                    ct)
                .ConfigureAwait(false)).Select(f => new Field(f.MethodologyVersionId, f.FieldCode, f.OtherMonths)));

            // All in one command: a script without a library, that is every one so far, costs no command more.
            var read = await IdPortions.ReadAsync(ids, portion => RecordedOf(db, portion), ct).ConfigureAwait(false);
            recorded.AddRange(read);

            var imported = read.Where(t => t.Kind == Import).Select(t => t.Library).Where(known.Add).ToList();
            var next = imported.Count == 0 ? [] : await PublishedAsync(db, imported, ct).ConfigureAwait(false);
            libraries.AddRange(next);
            scripts = [.. next.Select(v => v.Id).Except(ids)];
        }

        // One command more for a text that is not known yet.
        var tableColumns = await MethodologyTableColumns
            .OfVersionsAsync(db, recorded.Where(r => r.Kind == Text).Select(r => (r.VersionId, r.Code)).Distinct(), ct)
            .ConfigureAwait(false);
        return new MethodologyReaders(bindings, versions, fields, recorded, libraries, tableColumns);
    }

    private static async Task<List<Version>> PublishedAsync(EcrDbContext db, List<int> methodologyIds, CancellationToken ct)
        => (await IdPortions.ReadAsync(
                methodologyIds,
                portion => db.MethodologyVersions
                    .AsNoTracking()
                    .Where(v => v.Status == TemplateVersionStatus.Published && portion.Contains(v.MethodologyId))
                    .Select(v => new { v.Id, v.MethodologyId, v.Engine }),
                ct)
            .ConfigureAwait(false)).ConvertAll(v => new Version(v.Id, v.MethodologyId, v.Engine));

    private static IQueryable<Recorded> RecordedOf(EcrDbContext db, List<int> versionIds)
    {
        var ids = string.Join(',', versionIds.Select(id => id.ToString(CultureInfo.InvariantCulture)));
        var sql = $"""
            SELECT CAST({ReadTable} AS tinyint) AS Kind, t.MethodologyVersionId AS VersionId, t.TableCode AS Code, 0 AS Library
              FROM calc.MethodologyReadTable AS t
             WHERE t.MethodologyVersionId IN ({ids})
            UNION ALL
            SELECT CAST({Import} AS tinyint), i.MethodologyVersionId, N'', i.ImportedMethodologyId
              FROM calc.MethodologyImport AS i
             WHERE i.MethodologyVersionId IN ({ids})
            UNION ALL
            SELECT CAST({Output} AS tinyint), o.MethodologyVersionId, o.Code, 0
              FROM calc.MethodologyOutput AS o
             WHERE o.MethodologyVersionId IN ({ids})
            UNION ALL
            SELECT CAST({Taken} AS tinyint), v.Id, N'', 0
              FROM calc.MethodologyVersion AS v
             WHERE v.Id IN ({ids})
               AND EXISTS (SELECT 1 FROM calc.MethodologyDependency AS d WHERE d.ToMethodologyId = v.MethodologyId)
            UNION ALL
            SELECT CAST({Text} AS tinyint), v.Id, CONVERT(nvarchar(64), v.ScriptHash, 2), 0
              FROM calc.MethodologyVersion AS v
             WHERE v.Id IN ({ids}) AND v.ScriptHash IS NOT NULL
               AND EXISTS (SELECT 1 FROM calc.MethodologyReadTable AS r WHERE r.MethodologyVersionId = v.Id)
            """;
        return db.Database.SqlQueryRaw<Recorded>(sql);
    }

    /// <summary>No methodology is bound to a table of the document.</summary>
    public bool IsEmpty => _versions.Count == 0;

    /// <summary>The methodologies that read one of the changed columns.</summary>
    /// <param name="changed">Changed columns.</param>
    public HashSet<int> Of(ChangedNames changed)
        => [.. _versions.Where(v => Reads(v, changed)).Select(v => v.MethodologyId)];

    /// <summary>The tables of the document the methodologies are bound to.</summary>
    /// <param name="methodologyIds">Methodologies.</param>
    public HashSet<int> TablesOf(IReadOnlySet<int> methodologyIds)
        => [.. _bindings.Where(b => methodologyIds.Contains(b.MethodologyId)).Select(b => b.TableDefId)];

    /// <summary>The methodologies that, calculated in the month, take one of the changed month columns from a table they read by name.</summary>
    /// <param name="changed">Changed columns.</param>
    /// <param name="month">Number of the month.</param>
    /// <param name="since">Rows added or deleted since the months were calculated.</param>
    public HashSet<int> OfTablesIn(ChangedNames changed, int month, AddedOrDeletedRows since)
        => !changed.HasMonthsOfTables
            ? []
            :
            [
                .. _versions
                    .Where(v => v.Engine == MethodologyEngine.Script
                                && AnyOf(v, id => _tables[id].Any(table => changed.IsReadFromIn(
                                    table, MethodologyTableColumns.Of(_tableColumns, id, table), MethodologyTableColumns.NamedOf(_tableColumns, id, table),
                                    name => MethodologyTableColumns.MonthsOf(_tableColumns, id, table, name), month, since.In(table, month)))))
                    .Select(v => v.MethodologyId),
            ];

    private bool Reads(Version version, ChangedNames changed)
        => !changed.IsEmpty
           && (version.Engine != MethodologyEngine.Script
               ? changed.Codes.Count > 0
               : AnyOf(version, id => ReadsItself(id, version.MethodologyId, changed)));

    /// <summary>The version or a library it imports.</summary>
    private bool AnyOf(Version version, Func<int, bool> reads)
    {
        var seen = new HashSet<int> { version.Id };
        var next = new Queue<int>(seen);
        while (next.TryDequeue(out var id))
        {
            if (reads(id))
            {
                return true;
            }

            foreach (var library in _imports[id].Where(seen.Add))
            {
                next.Enqueue(library);
            }
        }

        return false;
    }

    /// <param name="versionId">Version of the methodology, or of a library it imports.</param>
    /// <param name="methodologyId">The methodology that is calculated.</param>
    /// <param name="changed">Changed columns.</param>
    private bool ReadsItself(int versionId, int methodologyId, ChangedNames changed)
    {
        var fields = _fields[versionId];
        return ((changed.Codes.Count > 0 || changed.UnknownReadsMonths) && !fields.Any())
               || _tables[versionId].Any(table => changed.IsReadFrom(table, MethodologyTableColumns.Of(_tableColumns, versionId, table)))
               || fields.Any(f => f.Code == MethodologyReadField.AllFields
                                  || changed.Codes.Contains(f.Code)
                                  || (f.OtherMonths && changed.MonthBases.Contains(f.Code))
                                  || (changed.MonthCodes.TryGetValue(f.Code, out var column)
                                      && _filled[methodologyId].Any(c => column.IsTakenBy(
                                          c.ColumnDefId, _outputs[methodologyId], _taken.Contains(methodologyId), c.HasCopy))));
    }
}
