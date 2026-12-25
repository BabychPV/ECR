// src/Ecr.Infrastructure/Jobs/MethodologyReaders.cs
using System.Globalization;
using System.Text.Json;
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

    /// <summary>Codes of the tables of <see cref="Codes"/>: a script may read them from another table (<c>calc.MethodologyReadTable</c>).</summary>
    public HashSet<string> Tables { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A script whose reads are not recorded counts as reading the month columns of other months too. For results of a run: they change rarely,
    /// and the months it names get a pass. An edit doesn't set it, or every edit of a month would touch the whole year.
    /// </summary>
    public bool UnknownReadsMonths { get; init; }

    /// <summary>Nothing changed that a script could read.</summary>
    public bool IsEmpty => Codes.Count == 0 && MonthBases.Count == 0;

    /// <summary>Adds the names of other changed columns.</summary>
    /// <param name="other">Their names.</param>
    public void Add(ChangedNames other)
    {
        Codes.UnionWith(other.Codes);
        MonthBases.UnionWith(other.MonthBases);
        Tables.UnionWith(other.Tables);
    }

    /// <summary>Adds a column that a script reads by its own code.</summary>
    /// <param name="snapshot">Template version of the column.</param>
    /// <param name="column">Column.</param>
    public void AddCode(TemplateVersionSnapshot snapshot, ColumnDef column)
    {
        Codes.Add(column.Code);
        if (snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == column.TableDefId) is { } table)
        {
            Tables.Add(table.Code);
        }
    }

    /// <summary>Adds a month column that a script reads for another month.</summary>
    /// <param name="snapshot">Template version of the column.</param>
    /// <param name="column">Column.</param>
    /// <param name="byTable">A script that reads its table by name counts too: for which month is not recorded.</param>
    public void AddMonth(TemplateVersionSnapshot snapshot, ColumnDef column, bool byTable)
    {
        MonthBases.UnionWith(MonthColumnNames.Of(snapshot, column.TableDefId).NamesOf(column));
        if (byTable && snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == column.TableDefId) is { } table)
        {
            Tables.Add(table.Code);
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
/// library reads, the script reads.
/// </remarks>
internal sealed class MethodologyReaders
{
    private sealed record Version(int Id, int MethodologyId, MethodologyEngine Engine);

    private readonly record struct Binding(int MethodologyId, int TableDefId);

    private sealed record TableOfDocument(long DocumentId, int Year, int TableDefId);

    private readonly record struct Field(int VersionId, string Code, bool OtherMonths);

    private readonly List<Binding> _bindings;
    private readonly List<Version> _versions;
    private readonly ILookup<int, Field> _fields;
    private readonly ILookup<int, string> _tables;

    /// <summary>The versions a version imports, those they import among them.</summary>
    private readonly ILookup<int, int> _imports;

    /// <summary>Stands for a library without a published version: nothing is recorded for it, so it may read anything.</summary>
    private const int UnknownLibrary = 0;

    /// <summary>A table a version reads by its code, or (<see cref="Library"/> is not 0) a methodology it imports.</summary>
    private sealed record TableOrLibrary(int VersionId, string Code, int Library);

    private MethodologyReaders(
        List<Binding> bindings, List<Version> versions, List<Field> fields, List<TableOrLibrary> tables, List<Version> libraries)
    {
        _bindings = bindings;
        _versions = versions;
        _fields = fields.ToLookup(f => f.VersionId);
        _tables = tables.Where(t => t.Library == 0).ToLookup(t => t.VersionId, t => t.Code);
        var versionsOf = libraries.ToLookup(v => v.MethodologyId, v => v.Id);
        _imports = tables
            .Where(t => t.Library != 0)
            .SelectMany(t => versionsOf[t.Library].DefaultIfEmpty(UnknownLibrary), (t, library) => (t.VersionId, library))
            .ToLookup(t => t.VersionId, t => t.library);
    }

    /// <summary>Reads what the published methodologies bound to the tables of the document in the year read.</summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="year">Year.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<MethodologyReaders> LoadAsync(EcrDbContext db, long documentId, int year, CancellationToken ct)
    {
        // ⛔ None of the reads has a limit: a version or a field that is cut makes the months that read it look unaffected.
        // Three narrow reads instead of one nested EXISTS (versions x bindings x table instances of ALL documents of the
        // year). Nothing is cached: a binding or a version saved just before the edit counts.
        // The seek on (PeriodKey, DocumentId) is forced: left to itself the server may read the whole year of every document
        // and filter. 1..99 is every sequence a period key may have (PeriodKey.IsValid), as in the range used before.
        var yearKeys = string.Join(',', Enumerable.Range(1, 99).Select(sequence =>
            ((year * 100) + sequence).ToString(CultureInfo.InvariantCulture)));
        var sql = $$"""
            SELECT DISTINCT i.TableDefId AS Value
              FROM doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
             WHERE i.PeriodKey IN ({{yearKeys}}) AND i.DocumentId = {0}
            """;
        var tableDefIds = await db.Database.SqlQueryRaw<int>(sql, documentId).ToListAsync(ct).ConfigureAwait(false);
        var bindings = await BindingsOfAsync(db, tableDefIds, ct).ConfigureAwait(false);
        return await OfBindingsAsync(db, bindings, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The same as <see cref="LoadAsync"/> for several documents: one command for their tables and one for the bindings. What the methodologies
    /// read is asked once for documents with the same tables, so the commands grow with the versions of the templates, not with the documents.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="asked">Documents with their years, without repetition.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<Dictionary<(long DocumentId, int Year), MethodologyReaders>> LoadManyAsync(
        EcrDbContext db, List<(long DocumentId, int Year)> asked, CancellationToken ct)
    {
        // 1..99 and the forced seek as in LoadAsync.
        var pairs = JsonSerializer.Serialize(asked.Select(a => new { d = a.DocumentId, y = a.Year }));
        var sequences = JsonSerializer.Serialize(Enumerable.Range(1, 99));
        var tables = (await db.Database
                .SqlQuery<TableOfDocument>(
                    $"""
                    SELECT DISTINCT a.D AS DocumentId, a.Y AS [Year], i.TableDefId
                      FROM OPENJSON({pairs}) WITH (D bigint '$.d', Y int '$.y') AS a
                     CROSS JOIN OPENJSON({sequences}) AS n
                     INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                        ON i.PeriodKey = a.Y * 100 + CAST(n.[value] AS int) AND i.DocumentId = a.D
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(t => (t.DocumentId, t.Year), t => t.TableDefId);
        var tableDefIds = tables.SelectMany(t => t).Distinct().ToList();
        var bindings = await BindingsOfAsync(db, tableDefIds, ct).ConfigureAwait(false);

        var result = new Dictionary<(long DocumentId, int Year), MethodologyReaders>();
        var ofTables = new Dictionary<string, MethodologyReaders>(StringComparer.Ordinal);
        foreach (var key in asked)
        {
            var bound = tables[key].ToHashSet();
            var own = bindings.FindAll(b => bound.Contains(b.TableDefId));
            var same = string.Join(',', own.Select(b => b.TableDefId).Distinct().Order());
            if (!ofTables.TryGetValue(same, out var readers))
            {
                ofTables[same] = readers = await OfBindingsAsync(db, own, ct).ConfigureAwait(false);
            }

            result[key] = readers;
        }

        return result;
    }

    private static async Task<List<Binding>> BindingsOfAsync(EcrDbContext db, List<int> tableDefIds, CancellationToken ct)
        => tableDefIds.Count == 0
            ? []
            : (await db.CalculationBindings
                .AsNoTracking()
                .Where(b => b.IsActive && tableDefIds.Contains(b.TableDefId))
                .Select(b => new { b.MethodologyId, b.TableDefId })
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false)).ConvertAll(b => new Binding(b.MethodologyId, b.TableDefId));

    private static async Task<MethodologyReaders> OfBindingsAsync(EcrDbContext db, List<Binding> bindings, CancellationToken ct)
    {
        if (bindings.Count == 0)
        {
            return new MethodologyReaders([], [], [], [], []);
        }

        var versions = await PublishedAsync(db, [.. bindings.Select(b => b.MethodologyId).Distinct()], ct).ConfigureAwait(false);

        var scripts = versions.Where(v => v.Engine == MethodologyEngine.Script).Select(v => v.Id).ToList();
        if (scripts.Count == 0)
        {
            return new MethodologyReaders(bindings, versions, [], [], []);
        }

        var fields = new List<Field>();
        var tables = new List<TableOrLibrary>();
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

            // The imports come with the tables: a script without a library, that is every one so far, costs no command more.
            var read = await IdPortions.ReadAsync(ids, portion => TablesAndLibraries(db, portion), ct).ConfigureAwait(false);
            tables.AddRange(read);

            var imported = read.Select(t => t.Library).Where(l => l != 0 && known.Add(l)).ToList();
            var next = imported.Count == 0 ? [] : await PublishedAsync(db, imported, ct).ConfigureAwait(false);
            libraries.AddRange(next);
            scripts = [.. next.Select(v => v.Id).Except(ids)];
        }

        return new MethodologyReaders(bindings, versions, fields, tables, libraries);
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

    private static IQueryable<TableOrLibrary> TablesAndLibraries(EcrDbContext db, List<int> versionIds)
    {
        var ids = string.Join(',', versionIds.Select(id => id.ToString(CultureInfo.InvariantCulture)));
        var sql = $"""
            SELECT t.MethodologyVersionId AS VersionId, t.TableCode AS Code, 0 AS Library
              FROM calc.MethodologyReadTable AS t
             WHERE t.MethodologyVersionId IN ({ids})
            UNION ALL
            SELECT i.MethodologyVersionId, N'', i.ImportedMethodologyId
              FROM calc.MethodologyImport AS i
             WHERE i.MethodologyVersionId IN ({ids})
            """;
        return db.Database.SqlQueryRaw<TableOrLibrary>(sql);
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

    private bool Reads(Version version, ChangedNames changed)
    {
        if (changed.IsEmpty)
        {
            return false;
        }

        if (version.Engine != MethodologyEngine.Script)
        {
            return changed.Codes.Count > 0;
        }

        var seen = new HashSet<int> { version.Id };
        var next = new Queue<int>(seen);
        while (next.TryDequeue(out var id))
        {
            if (ReadsItself(id, changed))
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

    private bool ReadsItself(int versionId, ChangedNames changed)
    {
        var fields = _fields[versionId];
        return ((changed.Codes.Count > 0 || changed.UnknownReadsMonths) && !fields.Any())
               || _tables[versionId].Any(changed.Tables.Contains)
               || fields.Any(f => f.Code == MethodologyReadField.AllFields
                                  || changed.Codes.Contains(f.Code)
                                  || (f.OtherMonths && changed.MonthBases.Contains(f.Code)));
    }
}
