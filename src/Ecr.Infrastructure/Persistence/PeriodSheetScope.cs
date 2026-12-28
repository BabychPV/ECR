// src/Ecr.Infrastructure/Persistence/PeriodSheetScope.cs
using System.Linq.Expressions;
using System.Reflection;
using System.Text.RegularExpressions;
using Ecr.Domain.Entities.Documents;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Рядок складу документа разом з аркушем, під яким живе його стан у періоді (<see cref="PeriodSheetScope"/>).
/// </summary>
/// <remarks>
/// ⚠ Клас з <c>init</c>-властивостями, а не позиційний запис: EF Core складає подальші <c>Where</c>/<c>Join</c> лише над
/// ініціалізацією членів (<c>new T { … }</c>), а над конструктором — ні.
/// </remarks>
internal sealed class PeriodSheet
{
    /// <summary>Рядок складу (<c>doc.DocumentSheet</c>).</summary>
    public DocumentSheet Sheet { get; init; } = null!;

    /// <summary>Період (<c>Рік*100+№</c>).</summary>
    public int PeriodKey { get; init; }

    /// <summary>
    /// <c>SheetDefId</c>, під яким живуть стани/екземпляри рядка в періоді; <c>null</c> — аркуша у версії періоду немає
    /// (рядок у цьому періоді не рахується).
    /// </summary>
    public int? StateSheetDefId { get; init; }
}

/// <summary>
/// ✎ B2 L0 (B-1, B-read): ЄДИНЕ правило «під яким <c>SheetDefId</c> живе стан рядка складу в періоді P» після переносу
/// версії «з місяця X». Перенос переписує <c>doc.DocumentSheet.SheetDefId</c> на аркуш ЧИННОЇ версії для всіх періодів, а
/// <c>wf.ApprovalState</c>/екземпляри старих періодів (&lt; X) лишаються на аркушах СТАРОЇ версії. Аркуш той самий, якщо
/// той самий код (прецедент — <c>DocumentStore.HasSheetAsync</c>).
/// </summary>
/// <remarks>
/// <para>
/// Правило: версія періоду документа — <c>doc.fn_TemplateVersionOf(d.ProjectId, d.TemplateId, P)</c> (<c>TemplateId IS NULL</c> —
/// <c>doc.fn_VersionOf</c>); у ній — не видалений логічно аркуш із кодом аркуша рядка складу. Немає — <c>null</c>:
/// аркуш, прибраний новою версією, не рахується в періодах ≥ X; доданий новою версією — у періодах &lt; X (рішення людини
/// 03.12, план B2 §6 п. 2). Версія періоду = версія рядка — результат дорівнює <c>s.SheetDefId</c> (без переносу нічого не
/// змінюється). Унікальність (версія, код) тримає <c>UQ_SheetDef</c>, тож збіг — щонайбільше один.
/// </para>
/// <para>
/// ✎ B2 (виправлення L1): правило «за кодом» діє лише для документа, що ЖИВЕ на версії періоду, — хоч один рядок його складу
/// має у ній аркуш із тим самим кодом (перенос переписує склад на чинну версію для всіх рядків, тож перенесений документ
/// завжди має такий збіг; винятки — лише прибраний аркуш і доданий, яких правило й мусить не рахувати). Документ, жоден
/// рядок якого у версії періоду не знаходиться (версії періоду немає — <c>doc.fn_TemplateVersionOf</c> дав <c>NULL</c> для
/// шаблону без пари в проєкті; версія періоду — іншого шаблону; версія на шкалі без переносу складу), лишається на
/// <c>s.SheetDefId</c>, як до B2: інакше такий документ втрачав би в періоді ВЕСЬ склад і ставав «чернеткою без аркушів».
/// </para>
/// <para>
/// Два вигляди одного правила: LINQ (<see cref="StateSheetDefIdExpression"/>, <see cref="InPeriod"/>,
/// <see cref="InPeriods"/>) для запитів EF і текст SQL (<see cref="SqlStateSheetDefId"/>) для сирих запитів переліків.
/// Паритет доводить <c>PeriodSheetScopeTests</c>. З'єднання зі станом лишається рівністю
/// <c>a.SheetDefId == StateSheetDefId</c> (seek у партиції <c>wf.ApprovalState</c> зберігається).
/// </para>
/// </remarks>
internal static partial class PeriodSheetScope
{
    private static readonly ConstructorInfo PeriodSheetCtor = typeof(PeriodSheet).GetConstructor(Type.EmptyTypes)!;
    private static readonly PropertyInfo SheetProperty = typeof(PeriodSheet).GetProperty(nameof(PeriodSheet.Sheet))!;
    private static readonly PropertyInfo PeriodKeyProperty = typeof(PeriodSheet).GetProperty(nameof(PeriodSheet.PeriodKey))!;
    private static readonly PropertyInfo StateProperty = typeof(PeriodSheet).GetProperty(nameof(PeriodSheet.StateSheetDefId))!;

    /// <summary>
    /// LINQ-вигляд правила: (рядок складу, період) → <c>SheetDefId</c> стану або <c>null</c>. Для складання у власні
    /// вирази; готові форми — <see cref="InPeriod"/> і <see cref="InPeriods"/>.
    /// </summary>
    /// <param name="db">Контекст (підзапити до <c>cfg.SheetDef</c> і <c>doc.Document</c> перекладаються в SQL).</param>
    public static Expression<Func<DocumentSheet, int, int?>> StateSheetDefIdExpression(EcrDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);
        return (s, periodKey) => (
                from own in db.SheetDefs
                where own.Id == s.SheetDefId
                from d in db.Documents
                where d.Id == s.DocumentId
                from sp in db.SheetDefs
                where sp.TemplateVersionId == (d.TemplateId == null
                          ? EcrDbContext.VersionOf(d.ProjectId, periodKey)
                          : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, periodKey))
                      && sp.Code == own.Code
                      && !sp.IsDeleted
                select (int?)sp.Id)
            .FirstOrDefault()
            // ✎ B2 (виправлення L1): документ, жоден рядок складу якого у версії періоду не знаходиться за кодом, на цій
            // версії не живе (немає версії, інший шаблон, шкала без переносу) — рядок лишається на своєму аркуші, як до B2.
            ?? (db.DocumentSheets.Any(x => x.DocumentId == s.DocumentId
                    && db.SheetDefs.Any(xo => xo.Id == x.SheetDefId
                        && db.Documents.Any(xd => xd.Id == x.DocumentId
                            && db.SheetDefs.Any(xp => xp.TemplateVersionId == (xd.TemplateId == null
                                    ? EcrDbContext.VersionOf(xd.ProjectId, periodKey)
                                    : EcrDbContext.TemplateVersionOf(xd.ProjectId, xd.TemplateId.Value, periodKey))
                                && xp.Code == xo.Code
                                && !xp.IsDeleted))))
                ? (int?)null
                : s.SheetDefId);
    }

    /// <summary>Рядки складу з аркушем стану за ОДИН період (параметр запиту).</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="sheets">Рядки складу (напр. <c>ApprovalSheetScope.InScope(db)</c>).</param>
    /// <param name="periodKey">Період.</param>
    /// <returns>Рядки з <see cref="PeriodSheet.StateSheetDefId"/>; <c>null</c> — рядок у періоді не рахується.</returns>
    public static IQueryable<PeriodSheet> InPeriod(EcrDbContext db, IQueryable<DocumentSheet> sheets, int periodKey)
    {
        ArgumentNullException.ThrowIfNull(sheets);
        var rule = StateSheetDefIdExpression(db);

        // Період — замикання, а не константа: EF Core робить із нього параметр (один план на всі періоди).
        var holder = new PeriodHolder(periodKey);
        var period = Expression.Property(Expression.Constant(holder), nameof(PeriodHolder.Value));
        var body = new ParameterSwap(rule.Parameters[1], period).Visit(rule.Body);
        var select = Expression.Lambda<Func<DocumentSheet, PeriodSheet>>(
            Expression.MemberInit(
                Expression.New(PeriodSheetCtor),
                Expression.Bind(SheetProperty, rule.Parameters[0]),
                Expression.Bind(PeriodKeyProperty, period),
                Expression.Bind(StateProperty, body)),
            rule.Parameters[0]);
        return sheets.Select(select);
    }

    /// <summary>Рядки складу × періоди (напр. місяці року) з аркушем стану на КОЖЕН період.</summary>
    /// <param name="db">Контекст.</param>
    /// <param name="sheets">Рядки складу.</param>
    /// <param name="periodKeys">Періоди (запит, напр. ключі <c>doc.Period</c> проєкту за рік).</param>
    public static IQueryable<PeriodSheet> InPeriods(EcrDbContext db, IQueryable<DocumentSheet> sheets, IQueryable<int> periodKeys)
    {
        ArgumentNullException.ThrowIfNull(sheets);
        ArgumentNullException.ThrowIfNull(periodKeys);
        var rule = StateSheetDefIdExpression(db);
        var result = Expression.Lambda<Func<DocumentSheet, int, PeriodSheet>>(
            Expression.MemberInit(
                Expression.New(PeriodSheetCtor),
                Expression.Bind(SheetProperty, rule.Parameters[0]),
                Expression.Bind(PeriodKeyProperty, rule.Parameters[1]),
                Expression.Bind(StateProperty, rule.Body)),
            rule.Parameters);
        return sheets.SelectMany(_ => periodKeys, result);
    }

    /// <summary>
    /// SQL-вигляд правила — скалярний підзапит для сирих запитів (<c>DocumentListSummaryStore</c>, <c>CampaignSummaryStore</c>).
    /// </summary>
    /// <param name="sheetAlias">Псевдонім <c>doc.DocumentSheet</c> у зовнішньому запиті (напр. <c>s</c>).</param>
    /// <param name="documentAlias">Псевдонім <c>doc.Document</c> ТОГО САМОГО документа (напр. <c>d</c>).</param>
    /// <param name="periodKeyExpression">Період: параметр (<c>@periodKey</c>) або колонка (<c>p.PeriodKey</c>).</param>
    /// <returns>Текст у дужках; <c>NULL</c> — аркуша у версії періоду немає.</returns>
    /// <exception cref="ArgumentException">Псевдонім чи вираз періоду — не простий ідентифікатор.</exception>
    /// <remarks>⚠ Внутрішні псевдоніми — <c>pss_own</c>/<c>pss_sp</c>: зовнішні з такими іменами заборонені.</remarks>
    public static string SqlStateSheetDefId(string sheetAlias, string documentAlias, string periodKeyExpression)
    {
        RequireIdentifier(sheetAlias, nameof(sheetAlias));
        RequireIdentifier(documentAlias, nameof(documentAlias));
        if (string.IsNullOrEmpty(periodKeyExpression) || !PeriodExpressionPattern().IsMatch(periodKeyExpression))
        {
            throw new ArgumentException($"Period expression '{periodKeyExpression}' is neither a parameter nor a column.", nameof(periodKeyExpression));
        }

        var d = documentAlias;
        var p = periodKeyExpression;
        var version = $"CASE WHEN {d}.TemplateId IS NULL THEN doc.fn_VersionOf({d}.ProjectId, {p}) "
                      + $"ELSE doc.fn_TemplateVersionOf({d}.ProjectId, {d}.TemplateId, {p}) END";
        return SqlStateSheetDefIdForVersion(sheetAlias, version);
    }

    /// <summary>
    /// ✎ perf-live-doc96: заготовка версій для переліків — <see cref="SqlStateSheetDefId"/> з версією періоду з табличної
    /// змінної <c>@pssVer</c> (<see cref="SqlMonthVersionTableOfProjects"/>) замість виклику функцій на кожну пару «рядок складу × аркуш».
    /// </summary>
    /// <param name="sheetAlias">Псевдонім <c>doc.DocumentSheet</c>.</param>
    /// <param name="documentAlias">Псевдонім <c>doc.Document</c> того самого документа.</param>
    /// <remarks>
    /// ⚠ Причина: <c>doc.fn_TemplateVersionOf</c> вбудовується SQL Server у КОЖНЕ порівняння <c>TemplateVersionId</c> обох
    /// гілок правила, і зведення переліку на 10 документах читало <c>cfg.SheetDef</c> 9 тис. разів (≈ 1 с CPU, live
    /// 0,7–1,0 с на кожне відкриття документа й переліку). Версія залежить лише від (проєкт, шаблон, період) — пар одиниці,
    /// тож рахується раз на пару. Правило те саме (та сама функція), тож результат той самий.
    /// </remarks>
    public static string SqlStateSheetDefIdMonthTable(string sheetAlias, string documentAlias)
    {
        RequireIdentifier(documentAlias, nameof(documentAlias));
        return SqlStateSheetDefIdForVersion(
            sheetAlias,
            $"(SELECT pss_v.v FROM @pssVer pss_v WHERE pss_v.p = {documentAlias}.ProjectId AND pss_v.t = ISNULL({documentAlias}.TemplateId, -1))");
    }

    /// <summary>Як <see cref="SqlStateSheetDefIdMonthTable"/>, але період — колонка <paramref name="periodColumn"/> (табличка <c>@pssVerY</c>, <see cref="SqlYearVersionTable"/>).</summary>
    /// <param name="sheetAlias">Псевдонім <c>doc.DocumentSheet</c>.</param>
    /// <param name="documentAlias">Псевдонім <c>doc.Document</c> того самого документа.</param>
    /// <param name="periodColumn">Колонка періоду, напр. <c>p.PeriodKey</c>.</param>
    /// <remarks>
    /// The sheet is looked up in <c>@pssMapY</c> and <c>@pssOwnY</c>, filled together with <c>@pssVerY</c>. With the rule worked out per row,
    /// each cell (sheet × month) went through all sheets of its document again: 48 thousand pages for 3 documents with 22 sheets.
    /// A sheet that <c>@pssMapY</c> does not know came into the composition after the map was made (the document moved to another version in between).
    /// It counts by itself, so that the cell is not lost: a lost cell would make a year look ready for the archive.
    /// </remarks>
    public static string SqlStateSheetDefIdYearTable(string sheetAlias, string documentAlias, string periodColumn)
    {
        RequireIdentifier(documentAlias, nameof(documentAlias));
        if (string.IsNullOrEmpty(periodColumn) || !PeriodExpressionPattern().IsMatch(periodColumn) || periodColumn.StartsWith('@'))
        {
            throw new ArgumentException($"Period expression '{periodColumn}' is not a column.", nameof(periodColumn));
        }

        RequireIdentifier(sheetAlias, nameof(sheetAlias));
        var version = $"ISNULL({SqlYearVersion(documentAlias, periodColumn)}, -1)";
        return $"(SELECT CASE WHEN pss_m.v IS NULL THEN {sheetAlias}.SheetDefId WHEN pss_m.st IS NOT NULL THEN pss_m.st "
               + $"WHEN EXISTS (SELECT 1 FROM @pssOwnY pss_o WHERE pss_o.d = {sheetAlias}.DocumentId AND pss_o.v = pss_k.v) THEN {sheetAlias}.SheetDefId END "
               + $"FROM (SELECT {version} AS v) pss_k LEFT JOIN @pssMapY pss_m ON pss_m.v = pss_k.v AND pss_m.own = {sheetAlias}.SheetDefId)";
    }

    /// <summary>
    /// ✎ fx-archive-readiness-perf: версія періоду <paramref name="periodColumn"/> документа <paramref name="documentAlias"/>
    /// з <c>@pssVerY</c> — той самий результат, що <c>doc.fn_TemplateVersionOf</c>/<c>doc.fn_VersionOf</c> у
    /// <see cref="SqlStateSheetDefId"/>, без виклику функцій на кожен рядок.
    /// </summary>
    /// <param name="documentAlias">Псевдонім <c>doc.Document</c>.</param>
    /// <param name="periodColumn">Колонка періоду, напр. <c>p.PeriodKey</c>.</param>
    public static string SqlYearVersion(string documentAlias, string periodColumn)
    {
        RequireIdentifier(documentAlias, nameof(documentAlias));
        if (string.IsNullOrEmpty(periodColumn) || !PeriodExpressionPattern().IsMatch(periodColumn) || periodColumn.StartsWith('@'))
        {
            throw new ArgumentException($"Period expression '{periodColumn}' is not a column.", nameof(periodColumn));
        }

        return $"(SELECT pss_v.v FROM @pssVerY pss_v WHERE pss_v.p = {documentAlias}.ProjectId AND pss_v.t = ISNULL({documentAlias}.TemplateId, -1) AND pss_v.k = {periodColumn})";
    }

    /// <summary>
    /// Оголошення й наповнення <c>@pssVer</c>: версія періоду <paramref name="periodVariable"/> для кожної пари
    /// (проєкт, шаблон) документів — тією самою функцією, що й <see cref="SqlStateSheetDefId"/>. Без фігурних дужок.
    /// </summary>
    /// <param name="periodVariable">Змінна періоду пакета, напр. <c>@pssPeriod</c>.</param>
    /// <param name="projectTable">Table variable with a column <c>v</c>: the projects asked for, others are not looked at.</param>
    public static string SqlMonthVersionTableOfProjects(string periodVariable, string projectTable)
    {
        RequireTableVariable(projectTable);
        return MonthVersionTable(periodVariable, $"doc.Document WHERE ProjectId IN (SELECT v FROM {projectTable})");
    }

    /// <summary>
    /// perf-doc-list-load: <see cref="SqlMonthVersionTableOfProjects"/> for the pairs of the given documents only (a list page,
    /// a document card). The rule and the shape of <c>@pssVer</c> are the same.
    /// </summary>
    /// <param name="periodVariable">Period variable of the batch, e.g. <c>@pssPeriod</c>.</param>
    /// <param name="documentTable">Table variable of the batch with the document ids in the column <c>id</c>, e.g. <c>@pssDocs</c>.</param>
    public static string SqlMonthVersionTable(string periodVariable, string documentTable)
    {
        RequireTableVariable(documentTable);
        return MonthVersionTable(periodVariable, $"{documentTable} pss_d JOIN doc.Document ON doc.Document.Id = pss_d.id");
    }

    /// <summary>
    /// perf-doc-list-load: declares and fills <c>@pssMap</c>: for every version in <c>@pssVer</c> and every template sheet in the
    /// composition of its documents, the sheet of that version with the same code (<c>st</c>; <c>NULL</c>: there is none).
    /// Goes after <see cref="SqlMonthVersionTable(string, string)"/> for the same documents. No braces.
    /// </summary>
    /// <param name="documentTable">Table variable of the batch with the document ids in the column <c>id</c>.</param>
    /// <remarks>
    /// Why not <see cref="SqlStateSheetDefIdMonthTable"/> per row: on a copy with 202 documents a page of 50 (965 sheets) read
    /// 80 thousand pages with it, more than with the functions (35 thousand). The page has a few dozen different sheets, so
    /// they are matched by code once, and a row only looks up its pair (4.4 thousand).
    /// </remarks>
    public static string SqlSheetMapTable(string documentTable)
    {
        RequireTableVariable(documentTable);
        return "DECLARE @pssMap TABLE (v int NOT NULL, own int NOT NULL, st int NULL, PRIMARY KEY (v, own));\n"
               + "INSERT INTO @pssMap (v, own, st)\n"
               + "SELECT pss_k.v, pss_k.SheetDefId, pss_sp.Id\n"
               + "FROM (SELECT DISTINCT ISNULL(pss_v.v, -1) AS v, pss_s.SheetDefId\n"
               + $"      FROM {documentTable} pss_j\n"
               + "      JOIN doc.Document pss_d ON pss_d.Id = pss_j.id\n"
               + "      JOIN @pssVer pss_v ON pss_v.p = pss_d.ProjectId AND pss_v.t = ISNULL(pss_d.TemplateId, -1)\n"
               + "      JOIN doc.DocumentSheet pss_s ON pss_s.DocumentId = pss_d.Id) pss_k\n"
               + "JOIN cfg.SheetDef pss_own ON pss_own.Id = pss_k.SheetDefId\n"
               + "LEFT JOIN cfg.SheetDef pss_sp ON pss_sp.TemplateVersionId = pss_k.v AND pss_sp.Code = pss_own.Code AND pss_sp.IsDeleted = 0;\n";
    }

    /// <summary>
    /// perf-doc-list-load: the set form of the rule, a derived table with the composition rows of the given documents and
    /// <c>StateSheetDefId</c>, the same value as <see cref="SqlStateSheetDefId"/> gives for the row. Both branches are
    /// here: the sheet of the period's version by code; <c>NULL</c> if there is none; the row's own sheet if no row of the
    /// document is found in that version. Needs <c>@pssVer</c> and <c>@pssMap</c>. No braces.
    /// </summary>
    /// <param name="documentTable">Table variable of the batch with the document ids in the column <c>id</c>.</param>
    public static string SqlStateSheetRows(string documentTable)
    {
        RequireTableVariable(documentTable);
        return "(SELECT pss_s.Id, pss_s.DocumentId, pss_s.SheetDefId, pss_s.IsIncluded, pss_s.CopyOfId, pss_s.CopyOrdinal, pss_s.NameOverrideL10n,\n"
               + "        CASE WHEN pss_m.st IS NOT NULL THEN pss_m.st WHEN pss_dv.lives = 0 THEN pss_s.SheetDefId END AS StateSheetDefId\n"
               + " FROM (SELECT pss_d.Id, ISNULL(pss_v.v, -1) AS v,\n"
               + "              CASE WHEN EXISTS (SELECT 1 FROM doc.DocumentSheet pss_xs\n"
               + "                                JOIN @pssMap pss_xm ON pss_xm.v = ISNULL(pss_v.v, -1) AND pss_xm.own = pss_xs.SheetDefId\n"
               + "                                WHERE pss_xs.DocumentId = pss_d.Id AND pss_xm.st IS NOT NULL) THEN 1 ELSE 0 END AS lives\n"
               + $"       FROM {documentTable} pss_j\n"
               + "       JOIN doc.Document pss_d ON pss_d.Id = pss_j.id\n"
               + "       JOIN @pssVer pss_v ON pss_v.p = pss_d.ProjectId AND pss_v.t = ISNULL(pss_d.TemplateId, -1)) pss_dv\n"
               + " JOIN doc.DocumentSheet pss_s ON pss_s.DocumentId = pss_dv.Id\n"
               + " JOIN @pssMap pss_m ON pss_m.v = pss_dv.v AND pss_m.own = pss_s.SheetDefId)";
    }

    /// <summary>
    /// The sheets a document has in a period, as a list with commas: the included originals, each by the rule (<see cref="SqlStateSheetDefId"/>). A scalar
    /// subquery; <c>NULL</c> if there are none. No braces.
    /// </summary>
    /// <param name="document">The id of the document: a parameter or a column.</param>
    /// <param name="period">The period: a parameter or a column.</param>
    /// <remarks>
    /// The version is found once for the document, not for every row: the rule row by row reads six times as many pages. Excluded rows still count for
    /// whether the document lives on the version. Copies need not: the original of a copy has the same sheet, and without them the index of the
    /// document is used, which holds the originals alone. A sheet of the version of the period itself stands for itself and is not looked for by its code.
    /// ⛔ Both reads of <c>cfg.SheetDef</c> are named: while the server took the table for small it went through the sheets of all templates.
    /// </remarks>
    internal static string SqlIncludedSheets(string document, string period)
        => $"""
            STUFF((SELECT CONCAT(N',', CASE WHEN pss_x.Found = 0 THEN pss_x.Own ELSE pss_x.OfPeriod END)
                     FROM (SELECT pss_s.IsIncluded, pss_s.SheetDefId AS Own, pss_m.Id AS OfPeriod, COUNT(pss_m.Id) OVER () AS Found
                             FROM doc.Document AS pss_d
                            CROSS APPLY (SELECT TOP (1) CASE WHEN pss_d.TemplateId IS NULL THEN doc.fn_VersionOf(pss_d.ProjectId, {period})
                                                             ELSE doc.fn_TemplateVersionOf(pss_d.ProjectId, pss_d.TemplateId, {period}) END AS Id) AS pss_v
                             JOIN doc.DocumentSheet AS pss_s ON pss_s.DocumentId = pss_d.Id AND pss_s.CopyOfId IS NULL
                             JOIN cfg.SheetDef AS pss_own WITH (FORCESEEK (PK_SheetDef (Id))) ON pss_own.Id = pss_s.SheetDefId
                            OUTER APPLY (SELECT pss_own.Id AS Id WHERE pss_own.TemplateVersionId = pss_v.Id AND pss_own.IsDeleted = 0
                                         UNION ALL
                                         SELECT pss_sp.Id FROM cfg.SheetDef AS pss_sp WITH (FORCESEEK (UQ_SheetDef (TemplateVersionId, Code)))
                                          WHERE pss_own.TemplateVersionId <> pss_v.Id
                                            AND pss_sp.TemplateVersionId = pss_v.Id AND pss_sp.Code = pss_own.Code AND pss_sp.IsDeleted = 0) AS pss_m
                            WHERE pss_d.Id = {document}) AS pss_x
                    WHERE pss_x.IsIncluded = 1 AND (pss_x.Found = 0 OR pss_x.OfPeriod IS NOT NULL)
                      FOR XML PATH(N'')), 1, 1, N'')
            """;

    private static void RequireTableVariable(string documentTable)
    {
        if (string.IsNullOrEmpty(documentTable) || !documentTable.StartsWith('@') || !PeriodExpressionPattern().IsMatch(documentTable))
        {
            throw new ArgumentException($"'{documentTable}' is not a variable.", nameof(documentTable));
        }
    }

    private static string MonthVersionTable(string periodVariable, string documents)
    {
        if (string.IsNullOrEmpty(periodVariable) || !periodVariable.StartsWith('@') || !PeriodExpressionPattern().IsMatch(periodVariable))
        {
            throw new ArgumentException($"'{periodVariable}' is not a variable.", nameof(periodVariable));
        }

        return "DECLARE @pssVer TABLE (p int NOT NULL, t int NOT NULL, v int NULL, PRIMARY KEY (p, t));\n"
               + "INSERT INTO @pssVer (p, t, v)\n"
               + "SELECT k.ProjectId, ISNULL(k.TemplateId, -1),\n"
               + $"       CASE WHEN k.TemplateId IS NULL THEN doc.fn_VersionOf(k.ProjectId, {periodVariable}) "
               + $"ELSE doc.fn_TemplateVersionOf(k.ProjectId, k.TemplateId, {periodVariable}) END\n"
               + $"FROM (SELECT DISTINCT ProjectId, TemplateId FROM {documents}) k;\n";
    }

    /// <summary>
    /// Оголошення й наповнення <c>@pssVerY</c>: версія КОЖНОГО періоду проєкту в межах (<paramref name="fromVariable"/>,
    /// <paramref name="toVariable"/>) для кожної пари (проєкт, шаблон) документів. Без фігурних дужок.
    /// </summary>
    /// <param name="fromVariable">Нижня межа ключа (не включно), змінна пакета.</param>
    /// <param name="toVariable">Верхня межа ключа (не включно), змінна пакета.</param>
    /// <param name="projectTable">Table variable with a column <c>v</c>: the projects asked for, others are not looked at.</param>
    public static string SqlYearVersionTable(string fromVariable, string toVariable, string projectTable)
    {
        foreach (var v in new[] { fromVariable, toVariable, projectTable })
        {
            if (string.IsNullOrEmpty(v) || !v.StartsWith('@') || !PeriodExpressionPattern().IsMatch(v))
            {
                throw new ArgumentException($"'{v}' is not a variable.", nameof(fromVariable));
            }
        }

        return YearVersionTable($" WHERE ProjectId IN (SELECT v FROM {projectTable})", $" AND pp.PeriodKey > {fromVariable} AND pp.PeriodKey < {toVariable}");
    }

    /// <summary>
    /// ✎ fx-archive-readiness-perf: <c>@pssVerY</c> для ВСІХ періодів (<c>doc.Period</c>) одного проєкту — для запитів
    /// «аркуші × періоди проєкту» (готовність року до архіву). Без фігурних дужок.
    /// </summary>
    /// <param name="projectVariable">Параметр проєкту, напр. <c>@projectId</c>.</param>
    public static string SqlProjectVersionTable(string projectVariable)
    {
        if (string.IsNullOrEmpty(projectVariable) || !projectVariable.StartsWith('@') || !PeriodExpressionPattern().IsMatch(projectVariable))
        {
            throw new ArgumentException($"'{projectVariable}' is not a variable.", nameof(projectVariable));
        }

        return YearVersionTable($" WHERE ProjectId = {projectVariable}", "");
    }

    private static string YearVersionTable(string documentFilter, string periodFilter)
        => "DECLARE @pssVerY TABLE (p int NOT NULL, t int NOT NULL, k int NOT NULL, v int NULL, PRIMARY KEY (p, t, k));\n"
           + "INSERT INTO @pssVerY (p, t, k, v)\n"
           + "SELECT k.ProjectId, ISNULL(k.TemplateId, -1), pp.PeriodKey,\n"
           + "       CASE WHEN k.TemplateId IS NULL THEN doc.fn_VersionOf(k.ProjectId, pp.PeriodKey) "
           + "ELSE doc.fn_TemplateVersionOf(k.ProjectId, k.TemplateId, pp.PeriodKey) END\n"
           + $"FROM (SELECT DISTINCT ProjectId, TemplateId FROM doc.Document{documentFilter}) k\n"
           + $"JOIN doc.Period pp ON pp.ProjectId = k.ProjectId{periodFilter};\n"
           + YearSheetTables;

    /// <summary>
    /// The rule for the versions in <c>@pssVerY</c> (<c>-1</c>: no version). <c>@pssMapY</c>: for a version and a sheet of a composition, the sheet of
    /// that version with the same code (<c>st</c>; <c>NULL</c>: there is none). <c>@pssOwnY</c>: documents of which no sheet at all is found in the
    /// version; they keep their own sheets.
    /// </summary>
    /// <remarks><c>FORCESEEK</c>: by <c>IX_DocumentSheet_Document</c>. Going by the average size of a project, the server reads the sheets of all documents, for a small one too.
    /// On <c>doc.Document</c>: by project. Beside one project of some thousands of documents the server went through all of them first (SQL Server 2025).</remarks>
    private const string YearSheetTables = """
        DECLARE @pssMapY TABLE (v int NOT NULL, own int NOT NULL, st int NULL, PRIMARY KEY (v, own));
        INSERT INTO @pssMapY (v, own, st)
        SELECT pss_k.v, pss_k.SheetDefId, pss_sp.Id
        FROM (SELECT DISTINCT pss_y.v, pss_s.SheetDefId
              FROM (SELECT DISTINCT p, t, ISNULL(v, -1) AS v FROM @pssVerY) pss_y
              JOIN doc.Document pss_d WITH (FORCESEEK) ON pss_d.ProjectId = pss_y.p AND ISNULL(pss_d.TemplateId, -1) = pss_y.t
              JOIN doc.DocumentSheet pss_s WITH (FORCESEEK) ON pss_s.DocumentId = pss_d.Id) pss_k
        JOIN cfg.SheetDef pss_own ON pss_own.Id = pss_k.SheetDefId
        LEFT JOIN cfg.SheetDef pss_sp ON pss_sp.TemplateVersionId = pss_k.v AND pss_sp.Code = pss_own.Code AND pss_sp.IsDeleted = 0;
        DECLARE @pssOwnY TABLE (d bigint NOT NULL, v int NOT NULL, PRIMARY KEY (d, v));
        INSERT INTO @pssOwnY (d, v)
        SELECT pss_d.Id, pss_y.v
        FROM (SELECT DISTINCT p, t, ISNULL(v, -1) AS v FROM @pssVerY) pss_y
        JOIN doc.Document pss_d WITH (FORCESEEK) ON pss_d.ProjectId = pss_y.p AND ISNULL(pss_d.TemplateId, -1) = pss_y.t
        WHERE NOT EXISTS (SELECT 1 FROM doc.DocumentSheet pss_xs WITH (FORCESEEK)
                          JOIN @pssMapY pss_xm ON pss_xm.v = pss_y.v AND pss_xm.own = pss_xs.SheetDefId
                          WHERE pss_xs.DocumentId = pss_d.Id AND pss_xm.st IS NOT NULL);

        """;

    private static string SqlStateSheetDefIdForVersion(string sheetAlias, string version)
    {
        RequireIdentifier(sheetAlias, nameof(sheetAlias));
        var s = sheetAlias;

        // ✎ B2 (виправлення L1): друга гілка ISNULL — документ, жоден рядок складу якого у версії періоду не знаходиться за
        // кодом, на цій версії не живе: рядок лишається на своєму аркуші (як LINQ-вигляд). ISNULL, а не COALESCE: той
        // розгортається в CASE і рахує підзапит першої гілки двічі.
        return "(ISNULL((SELECT TOP (1) pss_sp.Id FROM cfg.SheetDef pss_own "
               + "JOIN cfg.SheetDef pss_sp ON pss_sp.Code = pss_own.Code AND pss_sp.IsDeleted = 0 "
               + $"AND pss_sp.TemplateVersionId = {version} "
               + $"WHERE pss_own.Id = {s}.SheetDefId), "
               + "CASE WHEN NOT EXISTS (SELECT 1 FROM doc.DocumentSheet pss_xs "
               + "JOIN cfg.SheetDef pss_xo ON pss_xo.Id = pss_xs.SheetDefId "
               + "JOIN cfg.SheetDef pss_xp ON pss_xp.Code = pss_xo.Code AND pss_xp.IsDeleted = 0 "
               + $"AND pss_xp.TemplateVersionId = {version} "
               + $"WHERE pss_xs.DocumentId = {s}.DocumentId) THEN {s}.SheetDefId END))";
    }

    private static void RequireIdentifier(string alias, string name)
    {
        if (string.IsNullOrEmpty(alias)
            || !IdentifierPattern().IsMatch(alias)
            || alias.StartsWith("pss_", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Alias '{alias}' is not a simple SQL identifier (or is reserved by a rule).", name);
        }
    }

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();

    [GeneratedRegex(@"^(@[A-Za-z_][A-Za-z0-9_]*|[A-Za-z_][A-Za-z0-9_]*\.[A-Za-z_][A-Za-z0-9_]*)\z", RegexOptions.CultureInvariant)]
    private static partial Regex PeriodExpressionPattern();

    /// <summary>Носій періоду — EF Core перетворює доступ до його поля на параметр запиту.</summary>
    private sealed class PeriodHolder(int value)
    {
        public int Value { get; } = value;
    }

    /// <summary>Підміняє параметр виразу правила іншим виразом.</summary>
    private sealed class ParameterSwap(ParameterExpression from, Expression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}
