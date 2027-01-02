using System.Reflection;
using Ecr.TestKit;
using NetArchTest.Rules;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// Вісім архітектурних правил (tz/03 §3.3). Порушення кожного з них
/// виявляється не при написанні коду, а через місяці — коли межу вже
/// перетнули десятки разів.
/// </summary>
public sealed class LayerRulesTests
{
    private static readonly Assembly Domain = typeof(Ecr.Domain.Abstractions.IClock).Assembly;
    private static readonly Assembly Application = typeof(Ecr.Application.Ports.ICellStore).Assembly;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Правило_1_домен_не_залежить_ні_від_чого()
    {
        // Домен — це знання про предметну область. Щойно в ньому з'являється
        // EF або HTTP, його неможливо ні прочитати, ні перевірити окремо.
        var referenced = Domain.GetReferencedAssemblies()
            .Select(a => a.Name!)
            .Where(name => !name.StartsWith("System.", StringComparison.Ordinal)
                           && !name.Equals("System", StringComparison.Ordinal)
                           && !name.Equals("netstandard", StringComparison.Ordinal))
            .ToList();

        Assert.Empty(referenced);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Правило_2_застосунок_не_знає_про_інфраструктуру_і_EF_Core()
    {
        // Саме ця межа робить use-cases перевірюваними без бази. Один
        // DbContext у обробнику — і половина тестів починає вимагати SQL Server.
        var referenced = Application.GetReferencedAssemblies().Select(a => a.Name!).ToList();

        Assert.DoesNotContain(referenced, n => n.Contains("EntityFrameworkCore", StringComparison.Ordinal));
        Assert.DoesNotContain(referenced, n => n.Contains("Ecr.Infrastructure", StringComparison.Ordinal));
        Assert.DoesNotContain(referenced, n => n.Contains("Ecr.Adapters", StringComparison.Ordinal));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-11.9")]
    public void Правило_3_ядро_не_знає_про_AF_Excel_і_екологію()
    {
        // ⚠ «Екологія» тут — конкретні методики й формули НКОК. Ядро має
        // лишатися системою структурованої звітності: інакше наступна
        // методика стає зміною ядра, а не даними.
        foreach (var assembly in new[] { Domain, Application })
        {
            var referenced = assembly.GetReferencedAssemblies().Select(a => a.Name!).ToList();
            Assert.DoesNotContain(referenced, n => n.Contains("OSIsoft", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(referenced, n => n.Contains("OpenXml", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(referenced, n => n.Contains("Adapters", StringComparison.Ordinal));
        }
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-11.9")]
    public void Правило_3а_типи_Af_і_Legacy_лише_в_просторі_External()
    {
        // ФВ-11.9 дослівно: «типи Af* / Legacy* допустимі лише в ext». Правило 3
        // стереже лише посилання на збірки — тип LegacyXxx, оголошений будь-де
        // в ядрі, воно пропускає. `ext` у коді — простір імен із сегментом
        // `External` (`Entities.External`, `Services.External`).
        var offenders = new[] { Domain, Application }
            .SelectMany(a => a.GetTypes())
            .Where(t => IsExternalOnlyName(t.Name))
            .Where(t => !(t.Namespace ?? "").Split('.').Contains("External"))
            .Select(t => t.FullName)
            .ToList();

        Assert.Empty(offenders);
    }

    private static bool IsExternalOnlyName(string name)
    {
        var bare = name.Length > 1 && name[0] == 'I' && char.IsUpper(name[1]) ? name[1..] : name;
        return bare.StartsWith("Legacy", StringComparison.Ordinal)
               || (bare.Length > 2 && bare.StartsWith("Af", StringComparison.Ordinal) && char.IsUpper(bare[2]));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Правило_4_DbContext_не_зустрічається_у_контролерах()
    {
        // Контролер із DbContext — це другий прикладний шар, у якому те саме
        // правило живе вдруге і розходиться з першим.
        var offenders = SourceTree.Production("Ecr.Api")
            .Where(f => f.Path.Contains("/Controllers/", StringComparison.Ordinal))
            .SelectMany(f => f.CodeLines().Select(l => (f.Path, l.Line, l.Text)))
            .Where(x => x.Text.Contains("EcrDbContext", StringComparison.Ordinal))
            .Select(x => $"{x.Path}:{x.Line}")
            .ToList();

        Assert.Empty(offenders);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Правило_5_немає_блокувальних_викликів_Result_і_Wait()
    {
        // ⚠ `.Result` під навантаженням дає вичерпання пулу потоків і
        // взаємоблокування, яке неможливо відтворити на тесті: воно виникає
        // саме тоді, коли запитів багато — тобто в останній день періоду.
        // ⚠ Межа слова обов'язкова: без неї правило ловить `ResultDiffJson`
        // і будь-яку властивість, чиє ім'я починається з Result. Перше ж
        // хибне спрацювання перетворює архітектурний тест на шум, який
        // вимикають.
        var blocking = new System.Text.RegularExpressions.Regex(
            @"\.Result\b|\.Wait\(\)|\.GetAwaiter\(\)\.GetResult\(\)");

        var offenders = SourceTree.Production()
            .SelectMany(f => f.CodeLines().Select(l => (f.Path, l.Line, l.Text)))
            .Where(x => blocking.IsMatch(x.Text))
            .Select(x => $"{x.Path}:{x.Line}  {x.Text.Trim()}")
            .ToList();

        Assert.Empty(offenders);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    public void Правило_6_у_застосунку_немає_ToList_без_Take()
    {
        // ⚠ Правило про матеріалізацію З БАЗИ, а не про будь-який ToList.
        // `request.Rows.Where(...).ToList()` над списком у пам'яті нічого не
        // коштує; небезпечний саме `ToListAsync` над DbSet без межі — це
        // «віддати весь реєстр»: на тестових даних непомітно, на бойових
        // кладе і сервер, і клієнта.
        //
        // Перевіряються і Application, і Infrastructure: у першому запитів до
        // бази не має бути взагалі (правило 2), у другому вони й живуть.
        //
        // ⚠ Межа може бути записана і синтаксисом запиту: `where` у
        // `from … join … where …` обмежує вибірку так само, як `.Where(`.
        // Правило цього не знало і позначало ЛЕГІТИМНИЙ обмежений запит —
        // хибне спрацювання, після якого сторожа зазвичай просто вимикають.
        // Пропустити воно при цьому нічого не могло: запит без жодної межі
        // не має ні `.Where(`, ні `where`, і ловиться далі.
        var found = Rule6Offenders(SourceTree.Production("Ecr.Application", "Ecr.Infrastructure"));
        var offenders = found.Where(o => !Array.Exists(ReadWhole, w => Matches(o, w.Path, w.Read))).ToList();

        Assert.True(
            offenders.Count == 0,
            "A query without a bound. A `Take` that cuts without a word is not an answer (SilentReadLimitTests): read by key or"
            + " in pages; or refuse above a limit with its name and the number (`Take(limit + 1)`); or, for a small table where a"
            + $" part is worse than all, add it to ReadWhole with the reason:\n{string.Join("\n", offenders)}");

        var miscounted = ReadWhole
            .Where(w => found.Count(o => Matches(o, w.Path, w.Read)) != w.Count)
            .Select(w => $"  {w.Path}: {w.Read}, reviewed {w.Count}, in the code {found.Count(o => Matches(o, w.Path, w.Read))}")
            .ToList();
        Assert.True(miscounted.Count == 0, $"ReadWhole does not match the code:\n{string.Join("\n", miscounted)}");

        static bool Matches(string offender, string path, string read)
            => offender.StartsWith(path + ":", StringComparison.Ordinal) && offender.Contains(read, StringComparison.Ordinal);
    }

    /// <summary>
    /// Reads of a whole table that are a decision, not an oversight: small tables, where a part of the rows is worse
    /// than all of them and a refusal would close more than the read is worth. The path,
    /// the text the statement contains and the number of such statements.
    /// </summary>
    private static readonly (string Path, string Read, int Count)[] ReadWhole =
    [
        // The gas composition: hundreds of flows and versions, read whole by the page that lists them and by a calculation, which fails on a missing one.
        // The shares are those of the versions just read; the codes are compared to give a new version a free one.
        ("src/Ecr.Infrastructure/Persistence/GasCompositionStore.cs", "db.GasCompositionValues on v.Version.Id", 1),
        ("src/Ecr.Infrastructure/Persistence/GasCompositionStore.cs", "ListVersionCodesAsync", 1),
        ("src/Ecr.Infrastructure/Persistence/GasCompositionSnapshot.cs", "At(db.GasStreams, asOfUtc)", 1),
        ("src/Ecr.Infrastructure/Persistence/GasCompositionSnapshot.cs", "At(db.GasCompositionVersions, asOfUtc)", 1),

        // The published versions of one template that have a column more than the one just published. A version left out would keep a view that shows a
        // number the approved month does not have (F60).
        ("src/Ecr.Infrastructure/Reporting/ReportViewGenerator.cs", "SqlQuery<int>", 1),

        // Names of the month columns that were read by key just above: twelve a table and version. A name left out would be offered to a second value.
        ("src/Ecr.Infrastructure/Persistence/ReportDatasetStore.cs", "SqlQuery<MonthNameRow>", 1),

        // At most one row for each template: those whose report views are behind. One left out would call its data sets current (F336).
        ("src/Ecr.Infrastructure/Persistence/ReportDatasetStore.cs", "SqlQuery<ReportViewRebuild>", 1),

        // One row for each column of the edit, read by its key; a column left out would leave the months that read it without their mark.
        ("src/Ecr.Infrastructure/Jobs/ReaderMonthMarks.cs", "SqlQuery<ColumnOfVersion>", 1),

        // At most two rows for each table of one document; a table left out would let its sheet be approved without a word about it.
        ("src/Ecr.Infrastructure/Persistence/ChangedInputStore.cs", "SqlQuery<OwnTable>", 1),

        // One row for each column changed in another month of the year; one left out could name the wrong person.
        ("src/Ecr.Infrastructure/Persistence/ChangedInputStore.cs", "SqlQuery<OtherMonth>", 1),

        // The archived ones of the asked months, each found by its key: at most as many as were asked. One left out would lose its note.
        ("src/Ecr.Infrastructure/Persistence/SourceEmptyMonths.cs", "SqlQuery<int>", 1),

        // The columns are the parameter; a filler left out would empty numbers that a methodology or a rollup gives.
        ("src/Ecr.Infrastructure/Persistence/DocumentVersionMigrationStore.WithoutFormula.cs", "SqlQuery<int>", 1),

        // Places of the permits of the asked types: one row for each document, month and column that has such a permit, however many cells there are; so documents
        // by twelve months by permit columns, and the rows of the documents alone for the count. It grows with the documents, up to a row a cell if each
        // is in another table. One left out would count a document too few, or say of a place in use that it is free.
        ("src/Ecr.Infrastructure/Persistence/PermitStore.cs", "SqlQuery<Use>", 1),

        // Time zones of the projects decide when a role ends; a cut ends it by a wrong midnight, a refusal closes the sign-in.
        ("src/Ecr.Infrastructure/Security/RoleValidityZones.cs", "db.Projects", 1),

        // A project left out would be closed to the administrator, or could be neither granted nor denied.
        ("src/Ecr.Infrastructure/Security/AccessDecisionService.cs", "db.Projects", 1),
        ("src/Ecr.Infrastructure/Security/ResourceNameResolver.cs", "db.Projects", 1),

        // Settings of the site and the journal of deleted connections: tens.
        ("src/Ecr.Infrastructure/Persistence/PeriodStore.cs", "db.PeriodPolicies", 1),
        ("src/Ecr.Infrastructure/Persistence/Deletion/SourceDeletionStore.cs", "db.SourceDeletions", 1),

        // Permit groups and types: tens. A missing one takes its rows off the permit sheets.
        ("src/Ecr.Infrastructure/Persistence/PermitGroupStore.cs", "db.PermitGroups", 4),
        ("src/Ecr.Infrastructure/Persistence/PermitGroupStore.cs", "db.PermitGroupMembers", 1),
        ("src/Ecr.Infrastructure/Persistence/PermitRegistryIndex.cs", "db.PermitGroups", 1),
        ("src/Ecr.Infrastructure/Persistence/PermitTypeStore.cs", "db.PermitTypeDefs", 2),
        ("src/Ecr.Infrastructure/Persistence/PermitTypeStore.cs", "db.PermitTypeTables", 2),

        // Channels, their roles and the rules of notifications: handfuls. One left out is a person who is not told.
        ("src/Ecr.Infrastructure/Notifications/NotificationStore.cs", "db.NotificationChannels", 1),
        ("src/Ecr.Infrastructure/Notifications/NotificationStore.cs", "db.NotificationChannelRoles", 1),
        ("src/Ecr.Infrastructure/Notifications/NotificationStore.cs", "db.NotificationRules", 1),
        ("src/Ecr.Infrastructure/Notifications/NotificationDispatchStore.cs", "db.NotificationChannels", 1),
        ("src/Ecr.Infrastructure/Notifications/NotificationDispatchStore.cs", "db.NotificationRules", 1),

        // A unit or an edge left out is a wrong conversion or a result that is not recalculated.
        ("src/Ecr.Infrastructure/Persistence/UnitCatalog.cs", "db.Units", 1),
        ("src/Ecr.Infrastructure/DocumentDependencies/MethodologyRegistryEdges.cs", "db.MethodologyDependencies", 1),

        // One row by its key, which stands inside the text of the command: the lock of one project.
        ("src/Ecr.Infrastructure/Persistence/ProjectPurgeStore.cs", "Task LockProjectAsync(", 1),

        // One row, one number: whether no formula of one document is behind in the months of the parameter.
        ("src/Ecr.Infrastructure/Persistence/MethodologyStore.cs", "StaleFormulaRegistries.NothingBehind(", 1),

        // The documents of the list and its months are in the two queries this one joins; one row for each document and column with a late edit.
        ("src/Ecr.Infrastructure/Persistence/DocumentStore.cs", "from l in late", 1),

        // The rows of one page: their ids are the parameter, each a seek.
        ("src/Ecr.Infrastructure/Persistence/CellStyleStore.cs", "FROM OPENJSON({ids})", 1),

        // The cells of one run: their keys are the parameter, each a seek.
        ("src/Ecr.Infrastructure/Persistence/WaitingValueStore.cs", ".FromSqlRaw(ReadSql", 1),

        // Reads no table: one row for each month the caller put into the parameter.
        ("src/Ecr.Infrastructure/Persistence/MonthTemplateVersions.cs", "FROM OPENJSON({json})", 1),

        // The permits are the parameter, the text of the command stands in a constant: one row for each permit and document that uses it, as the same
        // question to the cells and the archive gives. They are counted together, so a limit would give a wrong number of documents (F340).
        ("src/Ecr.Infrastructure/Persistence/PermitHistoryUsage.cs", "SqlQuery<ArchivedEntryUsage.EntryDocument>", 1),

        // The same question with the months and columns, each once: from these places the documents a reader sees are counted (F300).
        ("src/Ecr.Infrastructure/Persistence/PermitHistoryUsage.cs", "SqlQuery<ArchivedEntryUsage.EntryPlace>", 1),

        // One permit, each record by itself: above a list that is cut stands how many of them a reader sees (F300).
        ("src/Ecr.Infrastructure/Persistence/PermitHistoryUsage.cs", "SqlQuery<RowRecord>", 1),
    ];

    /// <summary>
    /// Rule 6 predicate over the given files, split out so the guard has its own tests
    /// (<see cref="LayerRulesRule6Tests"/>).
    /// </summary>
    internal static IReadOnlyList<string> Rule6Offenders(IEnumerable<SourceFile> files) =>
        files
            .SelectMany(f => Statements(f).Select(st => (f.Path, st.Line, st.Text)))
            .Where(x => x.Text.Contains("ToListAsync(", StringComparison.Ordinal)
                        && x.Text.Contains("db.", StringComparison.Ordinal)
                        && !Rule6Bounded.IsMatch(x.Text))
            .Select(x => $"{x.Path}:{x.Line}  {x.Text.Trim()}")
            .ToList();

    // ⚠ Case-insensitive: a raw SQL `WHERE` (multi-line raw strings reach the rule as code lines) bounds the query
    // exactly like a C# `where`; a case-sensitive pattern flagged a legitimate bounded query.
    private static readonly System.Text.RegularExpressions.Regex Rule6Bounded = new(
        @"\.Where\(|\.Take\(|\bwhere\b|SqlQueryRaw",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-6.14")]
    public void Правило_7_перевірка_ролей_робиться_лише_через_IAccessDecisionService()
    {
        // ⚠ `User.IsInRole` і `[Authorize(Roles=…)]` бачать лише ім'я ролі, а
        // доступ у ECR залежить від РЕСУРСУ: проєкту, аркуша, періоду
        // (ФВ-6.14). Перевірка за роллю дає дозвіл там, де його не має бути.
        var offenders = SourceTree.Production()
            .SelectMany(f => f.CodeLines().Select(l => (f.Path, l.Line, l.Text)))
            .Where(x => x.Text.Contains("IsInRole", StringComparison.Ordinal)
                        || x.Text.Contains("Authorize(Roles", StringComparison.Ordinal)
                        || x.Text.Contains("RequireRole", StringComparison.Ordinal))
            .Select(x => $"{x.Path}:{x.Line}  {x.Text.Trim()}")
            .ToList();

        Assert.Empty(offenders);
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait("Requirement", "ФВ-6.14")]
    public void Правило_8_у_результатних_типах_немає_float_і_double()
    {
        // D-30: порядок додавання float змінює результат, і звірка з еталоном
        // стає неможливою. У звітності, яку подають у держорган, це
        // неприпустимо.
        var offenders = Types.InAssemblies([Domain, Application])
            .That().ArePublic()
            .GetTypes()
            .SelectMany(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                              .Select(p => (Type: t, Property: p)))
            .Where(x => x.Property.PropertyType == typeof(double)
                        || x.Property.PropertyType == typeof(float)
                        || x.Property.PropertyType == typeof(double?)
                        || x.Property.PropertyType == typeof(float?))
            .Select(x => $"{x.Type.FullName}.{x.Property.Name}")
            .ToList();

        Assert.Empty(offenders);
    }

    /// <summary>
    /// Оператори, склеєні з рядків: ланцюг LINQ переноситься на кілька рядків,
    /// і порядкова перевірка бачила б `.ToListAsync()` окремо від `.Where(...)`.
    /// A brace inside open parentheses ends nothing: in <c>.Where(...).Select(x => new { ... }).ToListAsync()</c> the bound stands before it.
    /// </summary>
    private static IEnumerable<(int Line, string Text)> Statements(SourceFile file)
    {
        var buffer = new System.Text.StringBuilder();
        var start = 0;

        foreach (var (line, text) in file.CodeLines())
        {
            if (buffer.Length == 0)
            {
                start = line;
            }

            buffer.Append(' ').Append(text);

            if (text.EndsWith(';') || ((text.EndsWith('{') || text.EndsWith('}')) && !EndsInsideAnonymousObject(buffer.ToString())))
            {
                yield return (start, buffer.ToString());
                buffer.Clear();
            }
        }

        if (buffer.Length > 0)
        {
            yield return (start, buffer.ToString());
        }
    }

    /// <summary>
    /// Whether the text stops inside the parentheses of a call that builds an anonymous object, or right behind that object. Not for a lambda
    /// with a body: its statements stand on their own.
    /// </summary>
    private static bool EndsInsideAnonymousObject(string text)
    {
        var last = text.LastIndexOf("=> new", StringComparison.Ordinal);
        if (last < 0)
        {
            last = text.LastIndexOf("select new", StringComparison.Ordinal);
        }

        if (last < 0)
        {
            return false;
        }

        // A named object with properties behind its arguments counts too, when the arguments are whole: in
        // <c>foreach (var x in y.Select(a => new B(a))) {</c> one parenthesis more is closed, and the brace opens a body.
        var match = System.Text.RegularExpressions.Regex.Match(
            text[last..], @"^(=>|select) new\s*(?<named>[\w.]+\s*(?<args>\([^;{}]*\))\s*(?=\{))?(\{[^;]*)?$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        var args = match.Groups["args"].Value;
        return match.Success && args.Count(c => c == '(') == args.Count(c => c == ')');
    }
}
