// src/Ecr.Infrastructure/Jobs/MethodologyReaders.cs
using System.Globalization;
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

    /// <summary>Codes of the tables of <see cref="Codes"/>: a script may read them from another table (<c>calc.MethodologyReadTable</c>).</summary>
    public HashSet<string> Tables { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A script whose reads are not recorded counts as reading the month columns of other months too. For results of a run: they change rarely,
    /// and the months it names get a pass. An edit doesn't set it, or every edit of a month would touch the whole year.
    /// </summary>
    public bool UnknownReadsMonths { get; init; }

    /// <summary>Nothing changed that a script could read.</summary>
    public bool IsEmpty => Codes.Count == 0 && MonthBases.Count == 0 && MonthCodes.Count == 0;

    /// <summary>Adds the names of other changed columns.</summary>
    /// <param name="other">Their names.</param>
    public void Add(ChangedNames other)
    {
        Codes.UnionWith(other.Codes);
        MonthBases.UnionWith(other.MonthBases);
        Tables.UnionWith(other.Tables);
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
        if (snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == column.TableDefId) is { } table)
        {
            Tables.Add(table.Code);
        }
    }

    /// <summary>Adds a month column that a script reads for another month: by its name and the number of the month, or by its code.</summary>
    /// <param name="snapshot">Template version of the column.</param>
    /// <param name="column">Column.</param>
    /// <param name="byTable">A script that reads its table by name counts too: for which month is not recorded.</param>
    public void AddMonth(TemplateVersionSnapshot snapshot, ColumnDef column, bool byTable)
    {
        MonthBases.UnionWith(MonthColumnNames.Of(snapshot, column.TableDefId).NamesOf(column));
        if (MonthColumnReads.MonthOf(column) is { } month)
        {
            AddMonthCode(column.Code, new MonthColumn(snapshot, month));
        }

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

    private readonly record struct Binding(int MethodologyId, int TableDefId, int ColumnDefId, bool HasCopy);

    private readonly record struct Field(int VersionId, string Code, bool OtherMonths);

    private readonly List<Binding> _bindings;
    private readonly ILookup<int, Binding> _filled;
    private readonly List<Version> _versions;
    private readonly ILookup<int, Field> _fields;
    private readonly ILookup<int, string> _tables;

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

    /// <summary>
    /// What is recorded of a version: a table it reads by its code, a methodology it imports, the code of an output, or that another methodology
    /// depends on it.
    /// </summary>
    private sealed record Recorded(byte Kind, int VersionId, string Code, int Library);

    private MethodologyReaders(
        List<Binding> bindings, List<Version> versions, List<Field> fields, List<Recorded> recorded, List<Version> libraries)
    {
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
        var copied = MonthColumnReads.CopiedSheets(db, documentId);
        var bindings = tableDefIds.Count == 0
            ? []
            : (await db.CalculationBindings
                .AsNoTracking()
                .Where(b => b.IsActive && tableDefIds.Contains(b.TableDefId))
                .Select(b => new
                {
                    b.MethodologyId,
                    b.TableDefId,
                    b.ColumnDefId,
                    HasCopy = db.TableDefs.Any(t => t.Id == b.TableDefId && copied.Contains(t.SheetDefId)),
                })
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false)).ConvertAll(b => new Binding(b.MethodologyId, b.TableDefId, b.ColumnDefId, b.HasCopy));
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

        return new MethodologyReaders(bindings, versions, fields, recorded, libraries);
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
            if (ReadsItself(id, version.MethodologyId, changed))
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
               || _tables[versionId].Any(changed.Tables.Contains)
               || fields.Any(f => f.Code == MethodologyReadField.AllFields
                                  || changed.Codes.Contains(f.Code)
                                  || (f.OtherMonths && changed.MonthBases.Contains(f.Code))
                                  || (changed.MonthCodes.TryGetValue(f.Code, out var column)
                                      && _filled[methodologyId].Any(c => column.IsTakenBy(
                                          c.ColumnDefId, _outputs[methodologyId], _taken.Contains(methodologyId), c.HasCopy)))));
    }
}
