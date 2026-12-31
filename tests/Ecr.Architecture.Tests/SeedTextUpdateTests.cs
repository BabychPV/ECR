using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// Секції «змінені тексти» і «прибрані ключі» сіду (спільні списки прологу і порції
/// <c>#UiChanged</c>/<c>#UiRemoved</c> файлів <c>seed/features</c>) не розходяться з каталогом.
/// </summary>
/// <remarks>
/// ⛔ Секція оновлює «старе → нове» на вже розгорнутих базах. «Нове», що не
/// збігається зі значенням у <c>MERGE sys_ecr.UiString</c>, дало б розгорнутій
/// базі один текст, а свіжій — інший; а наступна зміна того самого ключа без
/// рядка тут просто не дійшла б до розгорнутих баз.
/// </remarks>
public sealed partial class SeedTextUpdateTests
{
    private const string SeedFile = SeedSql.DisplayPath;

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "ФВ-14.9")]
    public void Нове_значення_кожного_оновлення_збігається_з_каталогом()
    {
        var text = SeedSql.Text;

        var updates = UpdateRows(text);
        var catalog = CatalogRows(text);

        // ⛔ Регулярка, що перестала збігатися, дала б порожній перелік і зелене.
        Assert.NotEmpty(updates);
        Assert.NotEmpty(catalog);

        var problems = new List<string>();
        foreach (var (key, lang, oldValue, newValue) in updates)
        {
            if (string.Equals(oldValue, newValue, StringComparison.Ordinal))
            {
                problems.Add($"  {key} ({lang}): старе й нове однакові — рядок нічого не оновлює.");
            }

            if (!catalog.TryGetValue((key, lang), out var current))
            {
                problems.Add($"  {key} ({lang}): ключа немає в MERGE sys_ecr.UiString.");
            }
            else if (!string.Equals(current, newValue, StringComparison.Ordinal))
            {
                problems.Add(
                    $"  {key} ({lang}): у секції нове «{newValue}», а в MERGE «{current}». "
                    + "Текст змінився ще раз — виправ «нове» в цьому рядку і додай рядок "
                    + $"«{newValue}» → «{current}».");
            }
        }

        var duplicates = updates
            .GroupBy(u => (u.Key, u.Lang, u.Old))
            .Where(g => g.Count() > 1)
            .Select(g => $"  {g.Key.Key} ({g.Key.Lang}): «{g.Key.Old}» повторюється.");
        problems.AddRange(duplicates);

        Assert.True(
            problems.Count == 0,
            $"Секція змінених текстів у {SeedFile} розійшлася з каталогом:"
            + Environment.NewLine + string.Join(Environment.NewLine, problems));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "ФВ-14.9")]
    public void Прибраного_ключа_немає_в_каталозі()
    {
        var text = SeedSql.Text;

        var removed = Section(text, RemovedTail, RemovedRow())
            .Concat(FeatureRows(text, FeatureRemovedInsert, RemovedRow()))
            .Select(m => (Key: Unquote(m.Groups[1].Value), Lang: m.Groups[2].Value))
            .ToList();
        var catalog = CatalogRows(text);

        Assert.NotEmpty(removed);
        Assert.NotEmpty(catalog);

        // ⛔ Ключ в обох місцях: MERGE вставив би його знову, а наступний старт
        // видалив би — і так на кожному старті, з інкрементом Revision щоразу.
        var both = removed
            .Where(r => catalog.ContainsKey((r.Key, r.Lang)))
            .Select(r => $"{r.Key} ({r.Lang})")
            .ToList();

        Assert.True(
            both.Count == 0,
            $"Ключі з секції «Прибрані ключі» в {SeedFile} досі є в MERGE sys_ecr.UiString — "
            + "або поверни ключ (прибери рядок із секції), або прибери його з MERGE: "
            + string.Join(", ", both));
    }

    /// <remarks>
    /// B183 → direct-ref P4: читання складу з документа вимкнути нічим (довідник і зв'язку знято), тож і банера, і фактів
    /// «Land читає довідник» немає; наявні бази прибирають їх рядками «Прибрані ключі». Мутація: повернути рядок каталогу чи
    /// прибрати рядок зі списку прибраних — червоний.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Directive", "HSE400")]
    public void Ключі_перемикача_складу_HSE400_прибрано_з_каталогу_й_наявних_баз()
    {
        string[] keys =
        [
            "health.hse400CompositionOff.title", "health.hse400CompositionOff.text", "health.facts.hse400Composition",
            "health.facts.hse400Composition.on", "health.facts.hse400Composition.off",
        ];
        var catalog = CatalogRows(SeedSql.Text);
        var removed = Section(SeedSql.Text, RemovedTail, RemovedRow())
            .Concat(FeatureRows(SeedSql.Text, FeatureRemovedInsert, RemovedRow()))
            .Select(m => (Unquote(m.Groups[1].Value), m.Groups[2].Value))
            .ToHashSet();

        foreach (var (key, lang) in keys.SelectMany(k => CatalogLangs.Select(l => (k, l))))
        {
            Assert.False(catalog.ContainsKey((key, lang)), $"{key} ({lang}) повернувся в каталог.");
            Assert.True(removed.Contains((key, lang)), $"{key} ({lang}) немає серед прибраних — лишиться в наявних базах.");
        }

        Assert.DoesNotContain(catalog, r => r.Value.Contains("ReadFromDocument", StringComparison.Ordinal)
                                            || r.Value.Contains("DocumentSourceBinding", StringComparison.Ordinal));
    }

    /// <summary>A text on the screen does not name one source template: any template can be a source.</summary>
    /// <remarks>
    /// No exception, the warning before a project is deleted included. Mutation: put the code back into any text - red.
    /// </remarks>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Requirement", "integ-source-doc-reader-generic")]
    public void Catalog_texts_do_not_name_one_source_template()
    {
        var named = CatalogRows(SeedSql.Text)
            .Where(r => r.Value.Contains("HSE400", StringComparison.OrdinalIgnoreCase)
                        || (r.Key.Item1.StartsWith("projects.purge.", StringComparison.Ordinal) && r.Value.Contains("tools/", StringComparison.OrdinalIgnoreCase)))
            .Select(r => $"  {r.Key.Item1} ({r.Key.Item2}): {r.Value}")
            .ToList();

        Assert.True(named.Count == 0, "Texts that name a source template:" + Environment.NewLine + string.Join(Environment.NewLine, named));
    }

    /// <summary>
    /// An approved month gets its mark from a changed value and from a newly published version alike, and the browser is not told which: a text
    /// that names only the data sends the person to look for a change that is not there.
    /// </summary>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [InlineData("calcStatus.approvedMonths")]
    [InlineData("calcStatus.approvedMonthsHint")]
    [InlineData("document.head.strip.changedLater")]
    public void The_mark_of_an_approved_month_names_both_reasons(string key)
    {
        var catalog = CatalogRows(SeedSql.Text);

        Assert.Contains("data", catalog[(key, "en")], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("methodology version", catalog[(key, "en")], StringComparison.Ordinal);
        Assert.Contains("данные", catalog[(key, "ru")], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("версия методологии", catalog[(key, "ru")], StringComparison.Ordinal);
        Assert.Contains("деректер", catalog[(key, "kz")], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("әдістеме нұсқасы", catalog[(key, "kz")], StringComparison.Ordinal);
    }

    /// <summary>The user guide quotes no name that the screen had before: a replaced or a removed text of the catalog.</summary>
    /// <remarks>
    /// Only what the seed itself knows to be former is judged: examples and headings in quotation marks are not names of the screen.
    /// ⚠ A former name that another key still has ("Rejected": no more a state of a sheet, still a word of the journal) passes: the guide
    /// does not say which key it quotes. A renamed text with a double needs a reading by a person.
    /// Mutation: put a former name back into a page ("Assign month…") - red.
    /// </remarks>
    [Theory]
    [Trait(TestCategories.Stage, TestCategories.Stage1)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Finding", "F312")]
    [InlineData("en", '“', '”')]
    [InlineData("ru", '«', '»')]
    [InlineData("kz", '«', '»')]
    public void The_user_guide_quotes_no_former_name_of_the_screen(string lang, char open, char close)
    {
        static string Plain(string name) => name.Trim().TrimEnd('.', ':', '…').ToUpperInvariant();

        var text = SeedSql.Text;
        var current = CatalogRows(text).Where(r => r.Key.Item2 == lang).Select(r => Plain(r.Value)).ToHashSet(StringComparer.Ordinal);
        // "Below {limit} %" is on the screen as "Below 90 %".
        var filled = current.Where(name => name.Contains('{', StringComparison.Ordinal) && Placeholder().Replace(name, string.Empty).Count(char.IsLetter) > 3)
            .Select(name => new Regex("^" + string.Join(@"\S+", Placeholder().Split(name).Select(Regex.Escape)) + "$"))
            .ToList();
        var former = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var update in UpdateRows(text).Where(u => u.Lang == lang))
        {
            former[Plain(update.Old)] = $"{update.Key}, now {update.New}";
        }

        foreach (var removed in Section(text, RemovedTail, RemovedRow()).Concat(FeatureRows(text, FeatureRemovedInsert, RemovedRow())))
        {
            if (removed.Groups[2].Value == lang)
            {
                former.TryAdd(Plain(Unquote(removed.Groups[3].Value)), $"{Unquote(removed.Groups[1].Value)}, removed");
            }
        }

        var pages = Directory.GetFiles(Path.Combine(Root(), "docs", "user", "guide", lang), "*.md");
        Assert.NotEmpty(pages);
        Assert.NotEmpty(former);

        var quotes = new Regex($"{open}([^{open}{close}]+){close}");
        var quoted = pages
            .SelectMany(page => File.ReadAllLines(page).SelectMany((line, index) => quotes.Matches(line)
                .Select(m => (Place: $"{Path.GetFileName(page)}:{index + 1}", Name: m.Groups[1].Value))))
            .ToList();
        Assert.NotEmpty(quoted);

        var stale = quoted
            .Where(q => former.ContainsKey(Plain(q.Name)) && !current.Contains(Plain(q.Name))
                        && !filled.Any(name => name.IsMatch(Plain(q.Name))))
            .Select(q => $"  {lang}/{q.Place}: {q.Name} ({former[Plain(q.Name)]})")
            .ToList();
        Assert.True(stale.Count == 0, "The guide quotes former names of the screen:" + Environment.NewLine + string.Join(Environment.NewLine, stale));
    }

    private static string Root()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Ecr.sln")))
        {
            folder = folder.Parent;
        }

        return folder?.FullName ?? throw new InvalidOperationException("Ecr.sln is not found above the test folder.");
    }

    private static readonly string[] CatalogLangs = ["en", "ru", "kz"];

    /// <summary>
    /// Рядки змінених текстів: спільна секція прологу плюс порції
    /// <c>INSERT INTO #UiChanged</c> файлів <c>seed/features</c> (їх застосовує епілог).
    /// </summary>
    private static List<(string Key, string Lang, string Old, string New)> UpdateRows(string text)
        => Section(text, UpdateTail, UpdateRow())
            .Concat(FeatureRows(text, FeatureChangedInsert, UpdateRow()))
            .Select(m => (Unquote(m.Groups[1].Value), m.Groups[2].Value,
                          Unquote(m.Groups[3].Value), Unquote(m.Groups[4].Value)))
            .ToList();

    /// <summary>
    /// Рядки порцій <c>INSERT INTO #UiChanged|#UiRemoved</c> (до найближчого <c>GO</c>).
    /// </summary>
    private static List<Match> FeatureRows(string text, string insert, Regex row)
    {
        var result = new List<Match>();
        var pos = 0;
        while ((pos = text.IndexOf(insert, pos, StringComparison.Ordinal)) >= 0)
        {
            var stop = text.IndexOf("\nGO", pos, StringComparison.Ordinal);
            Assert.True(stop > pos, $"Порція «{insert}» у {SeedFile} не закінчується GO.");
            result.AddRange(row.Matches(text[pos..stop]));
            pos = stop;
        }

        return result;
    }

    private const string FeatureChangedInsert = "INSERT INTO #UiChanged";

    private const string FeatureRemovedInsert = "INSERT INTO #UiRemoved";

    /// <summary>Рядки <c>VALUES</c> секції, що закінчується <paramref name="tail"/>.</summary>
    private static MatchCollection Section(string text, string tail, Regex row)
    {
        var end = text.IndexOf(tail, StringComparison.Ordinal);
        Assert.True(end >= 0, $"У {SeedFile} немає секції, що закінчується «{tail}».");

        var start = text.LastIndexOf("(VALUES", end, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Секція «{tail}» у {SeedFile} не має VALUES.");

        return row.Matches(text[start..end]);
    }

    /// <summary>Рядки en-каталогу (порції <c>INSERT INTO #UiEn</c>) і перекладів: (ключ, мова) → значення.</summary>
    private static Dictionary<(string, string), string> CatalogRows(string text)
    {
        var block = SeedSql.EnCatalogOf(text);
        Assert.True(block.Length > 0, $"У {SeedFile} немає порцій en-каталогу ({SeedSql.EnCatalogInsert}).");

        var rows = new Dictionary<(string, string), string>();
        foreach (Match m in CatalogRow().Matches(block))
        {
            rows[(Unquote(m.Groups[1].Value), m.Groups[2].Value)] = Unquote(m.Groups[3].Value);
        }

        // ru/kz живуть окремими порціями `INSERT INTO #I18N … OPTION (RECOMPILE)`
        // (рядки без прапорця Scope): «нове» в секції має дорівнювати й їм.
        var pos = 0;
        while ((pos = text.IndexOf("INSERT INTO #I18N", pos, StringComparison.Ordinal)) >= 0)
        {
            var stop = text.IndexOf("OPTION (RECOMPILE)", pos, StringComparison.Ordinal);
            Assert.True(stop > pos, $"Порція #I18N у {SeedFile} не закінчується OPTION (RECOMPILE).");
            foreach (Match m in RemovedRow().Matches(text[pos..stop]))
            {
                rows[(Unquote(m.Groups[1].Value), m.Groups[2].Value)] = Unquote(m.Groups[3].Value);
            }

            pos = stop;
        }

        return rows;
    }

    private static string Unquote(string sql) => sql.Replace("''", "'", StringComparison.Ordinal);

    private const string UpdateTail = ") AS s ([Key], Lang, OldVal, NewVal)";

    private const string RemovedTail = ") AS s ([Key], Lang, OldVal)";

    [GeneratedRegex(@"\(\s*N'((?:[^']|'')*)'\s*,\s*N'([a-z]{2})'\s*,\s*N'((?:[^']|'')*)'\s*,\s*N'((?:[^']|'')*)'\s*\)")]
    private static partial Regex UpdateRow();

    [GeneratedRegex(@"\(\s*N'((?:[^']|'')*)'\s*,\s*N'([a-z]{2})'\s*,\s*N'((?:[^']|'')*)'\s*\)")]
    private static partial Regex RemovedRow();

    [GeneratedRegex(@"\{[^{}]*\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"\(\s*N'((?:[^']|'')*)'\s*,\s*N'([a-z]{2})'\s*,\s*N'((?:[^']|'')*)'\s*,\s*[01]\s*\)")]
    private static partial Regex CatalogRow();
}
