using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Операції над версією шаблону, які неможливо виразити через EF без гонки.
/// </summary>
/// <remarks>
/// ⚠ Файла немає в дереві `05-skeleton.md` §1: порт уведений `Q-032`,
/// реалізація — `Q-050`.
/// </remarks>
public sealed partial class TemplateVersionStore(EcrDbContext db, IMetadataCache? metadata = null) : ITemplateVersionStore
{
    /// <summary>Вид похідних даних кешу метаданих: граф залежностей формул версії.</summary>
    private const string DependenciesKind = "formulaDependencies";

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ ОДИН statement із <c>OUTPUT</c> (<c>R-B7</c>). Послідовність
    /// «прочитати → додати одиницю → записати» під паралельними
    /// презентаційними правками дає два однакові значення ревізії, а ревізія —
    /// це ключ кешу <c>v{id}:r{rev}</c>. Два різні знімки під одним ключем
    /// означають, що частина інстансів віддає стару структуру, і знайти це
    /// потім практично неможливо.
    /// </remarks>
    public async Task<int> IncrementPresentationRevisionAsync(int templateVersionId, CancellationToken ct)
    {
        var connection = (SqlConnection)db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
        }

        await using var command = connection.CreateCommand();
        if (db.Database.CurrentTransaction is { } tx)
        {
            command.Transaction = (SqlTransaction)tx.GetDbTransaction();
        }

        command.CommandText = """
            UPDATE cfg.TemplateVersion
            SET    PresentationRevision = PresentationRevision + 1
            OUTPUT inserted.PresentationRevision
            WHERE  Id = @id;
            """;
        command.Parameters.AddWithValue("@id", templateVersionId);

        var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is null or DBNull
            ? throw new NotFoundException(
                "ECR-TMPL-0404",
                $"Версії шаблону {templateVersionId} не існує.",
                new Dictionary<string, object?>
                {
                    // Той самий ключ, що Repository<T,TId>.GetAsync/CreateDocumentHandler/
                    // TableRelationHandlers та решта: той самий факт «версії немає».
                    ["messageKey"] = "err.ECR-TMPL-0404.templateVersion",
                    ["versionId"] = templateVersionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                })
            : (int)result;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Блокуюче читання (<c>UPDLOCK</c>) обходить версіонування рядків
    /// RCSI: звичайний <c>SELECT</c> тут віддав би знімок до чужого коміту й
    /// не чекав би ні на кого — тобто не серіалізував би нічого. <c>HOLDLOCK</c>
    /// тримає блок до кінця транзакції навіть для відсутнього рядка.
    ///
    /// ⚠ Поза транзакцією блок звільнився б одразу після statement — виклик
    /// без неї є помилкою програміста, а не станом даних, тому
    /// <see cref="InvalidOperationException"/>, а не мовчазне «ніби заблоковано».
    /// </remarks>
    public async Task<Domain.Enums.TemplateVersionStatus> LockVersionForUpdateAsync(
        int templateVersionId, CancellationToken ct)
    {
        var tx = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException(
                "LockVersionForUpdateAsync called outside a transaction: the version row lock would be released immediately.");

        var connection = (SqlConnection)db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
        }

        await using var command = connection.CreateCommand();
        command.Transaction = (SqlTransaction)tx.GetDbTransaction();
        command.CommandText = """
            SELECT Status
            FROM   cfg.TemplateVersion WITH (UPDLOCK, HOLDLOCK, ROWLOCK)
            WHERE  Id = @id;
            """;
        command.Parameters.AddWithValue("@id", templateVersionId);

        var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is null or DBNull
            ? throw new NotFoundException(
                "ECR-TMPL-0404",
                $"Версії шаблону {templateVersionId} не існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0404.templateVersion",
                    ["versionId"] = templateVersionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                })
            : (Domain.Enums.TemplateVersionStatus)Convert.ToByte(result, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Питання не про кількість, а про факт: якщо на версії вже є документи,
    /// структурна правка заборонена незалежно від того, один він чи мільйон.
    /// Тому <c>AnyAsync</c>, а не <c>CountAsync</c>.
    /// </remarks>
    public Task<bool> HasDocumentsAsync(int templateVersionId, CancellationToken ct)
        => db.Documents
             .AsNoTracking()
             .Join(db.Projects.AsNoTracking(),
                   d => d.ProjectId,
                   p => p.Id,
                   // ✎ B74 P3 (D-576): версія ПАРИ проєкт × шаблон документа; без пари — версія проєкту, як доти.
                   (d, p) => new { d.ProjectId, d.TemplateId, Current = db.ProjectTemplates.Where(pt => pt.ProjectId == d.ProjectId && pt.TemplateId == d.TemplateId).Select(pt => (int?)pt.CurrentTemplateVersionId).FirstOrDefault() ?? p.TemplateVersionId })
             // ✎ B2 L1 (знахідки 12–13): «на версії» — і чинна версія пари, і версія зі ШКАЛИ проєкту: після переносу «з місяця»
             // старі періоди документа живуть на попередній версії, тож вона не «порожня» (структурні правки заборонені).
             .AnyAsync(x => x.Current == templateVersionId
                            || db.ProjectTemplateVersions.Any(t => t.ProjectId == x.ProjectId
                                && (x.TemplateId == null || t.TemplateId == x.TemplateId)
                                && t.TemplateVersionId == templateVersionId), ct);

    /// <inheritdoc />
    public Task<bool> HasApprovalRouteStepsAsync(int templateVersionId, CancellationToken ct)
        => db.ApprovalRoutes
             .AsNoTracking()
             // ✎ B155: і маршрут ШАБЛОНУ версії (усі проєкти або виняток проєкту) — він діє для всіх версій шаблону.
             .AnyAsync(r => (r.TemplateVersionId == templateVersionId
                             || (r.TemplateId != null
                                 && db.TemplateVersions.Any(v => v.Id == templateVersionId && v.TemplateId == r.TemplateId)))
                            && r.IsActive
                            && db.ApprovalSteps.Any(s => s.ApprovalRouteId == r.Id), ct);

    /// <inheritdoc />
    /// <remarks>Той самий шлях через проєкт, що <see cref="HasDocumentsAsync"/>.</remarks>
    public Task<int> CountDocumentsAsync(int templateVersionId, CancellationToken ct)
        => db.Documents
             .AsNoTracking()
             .Join(db.Projects.AsNoTracking(),
                   d => d.ProjectId,
                   p => p.Id,
                   // ✎ B74 P3 (D-576): версія ПАРИ проєкт × шаблон документа; без пари — версія проєкту, як доти.
                   (d, p) => new { d.ProjectId, d.TemplateId, Current = db.ProjectTemplates.Where(pt => pt.ProjectId == d.ProjectId && pt.TemplateId == d.TemplateId).Select(pt => (int?)pt.CurrentTemplateVersionId).FirstOrDefault() ?? p.TemplateVersionId })
             // ✎ B2 L1 (знахідки 12–13): як у HasDocumentsAsync — документ лічиться раз: і на чинній версії, і на версії зі шкали.
             .CountAsync(x => x.Current == templateVersionId
                              || db.ProjectTemplateVersions.Any(t => t.ProjectId == x.ProjectId
                                  && (x.TemplateId == null || t.TemplateId == x.TemplateId)
                                  && t.TemplateVersionId == templateVersionId), ct);

    /// <inheritdoc />
    public async Task<int> CreateDraftAsync(
        int templateId, string versionNumber, int userId, DateTime utcNow, CancellationToken ct)
    {
        if (!await db.Templates.AnyAsync(t => t.Id == templateId, ct).ConfigureAwait(false))
        {
            throw new NotFoundException(
                "ECR-TMPL-0404", $"Template {templateId} not found.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0404.template",
                    ["templateId"] = templateId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        await EnsureVersionNumberFreeAsync(templateId, versionNumber, ct).ConfigureAwait(false);

        var version = new TemplateVersion(templateId, versionNumber, userId, utcNow);
        db.TemplateVersions.Add(version);
        await SaveMappingDuplicatesAsync(ct).ConfigureAwait(false);

        return version.Id;
    }

    /// <inheritdoc />
    public async Task<TemplateVersion> GetWithStructureAsync(int templateVersionId, CancellationToken ct)
        => await db.TemplateVersions
               // ⚠ БЕЗ AsNoTracking, на відміну від `CloneAsync`: публікація
               // міняє стан версії й проставляє формулам порядок обчислення.
               .Include(v => v.Sheets).ThenInclude(sheet => sheet.Tables).ThenInclude(t => t.Columns)
               .Include(v => v.Sheets).ThenInclude(sheet => sheet.Tables).ThenInclude(t => t.Rows)
               .Include(v => v.Sheets).ThenInclude(sheet => sheet.Tables).ThenInclude(t => t.Formulas)
               .Include(v => v.Sheets).ThenInclude(sheet => sheet.Tables).ThenInclude(t => t.ValidationRules)
            .Include(v => v.Sheets).ThenInclude(sheet => sheet.Tables).ThenInclude(t => t.HeaderGroups)
               .Include(v => v.HeaderFields)

               // ⛔ AsSplitQuery, а не один нероздільний запит (аудит
               // 2026-09-16, §6.3). Чотири СЕСТРИНСЬКІ колекції
               // (Columns/Rows/Formulas/ValidationRules) під тим самим Tables в
               // одному запиті дають ДЕКАРТІВ ДОБУТОК замість суми: на шаблоні
               // з десятками колонок і рядків це десятки тисяч зайвих рядків по
               // мережі на кожну публікацію. Той самий дефект уже виправлений у
               // `MetadataCache.LoadAsync` (окремі запити на колекцію), але не
               // в цьому, другому шляху до тієї самої структури.
               .AsSplitQuery()
               .FirstOrDefaultAsync(v => v.Id == templateVersionId, ct)
               .ConfigureAwait(false)
           ?? throw new NotFoundException(
               "ECR-TMPL-0404",
               $"Версії шаблону {templateVersionId} не існує.",
               new Dictionary<string, object?>
               {
                   ["messageKey"] = "err.ECR-TMPL-0404.templateVersion",
                   ["versionId"] = templateVersionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
               });

    /// <inheritdoc />
    public async Task<int> CloneAsync(
        int sourceVersionId, string newVersion, int userId, DateTime utcNow, CancellationToken ct)
    {
        // ⚠ AsNoTracking навмисно: граф зараз перетворять на НОВІ сутності
        // скиданням ключів. Відстежувані об'єкти EF сприйняв би як зміну
        // джерела — тобто спроба клонувати перетворилася б на псування
        // оригіналу.
        var source = await db.TemplateVersions
            .AsNoTracking()
            .Include(v => v.Sheets).ThenInclude(sheet => sheet.Tables).ThenInclude(t => t.Columns)
            .Include(v => v.Sheets).ThenInclude(sheet => sheet.Tables).ThenInclude(t => t.Rows)
            .Include(v => v.Sheets).ThenInclude(sheet => sheet.Tables).ThenInclude(t => t.Formulas)
            .Include(v => v.Sheets).ThenInclude(sheet => sheet.Tables).ThenInclude(t => t.ValidationRules)
            .Include(v => v.Sheets).ThenInclude(sheet => sheet.Tables).ThenInclude(t => t.HeaderGroups)
            .Include(v => v.HeaderFields)

            // ⛔ Той самий декартів добуток, що й у `GetWithStructureAsync`
            // (аудит §6.3) — і тут він дорожчий: клон читає ВСЮ структуру.
            .AsSplitQuery()
            .FirstOrDefaultAsync(v => v.Id == sourceVersionId, ct)
            .ConfigureAwait(false)
            ?? throw new NotFoundException(
                "ECR-TMPL-0404",
                $"Версії шаблону {sourceVersionId} не існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0404.templateVersion",
                    ["versionId"] = sourceVersionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });

        // ⛔ X-30 (UX-прохід, четвертий раунд): номер, що вже є в шаблоні, —
        // `409` з ключем, а не `UQ_TemplateVersion` → голий `500`. Цей шлях
        // перевірки не мав зовсім, на відміну від `CreateDraftAsync` поруч.
        // Шаблон — той, що в ДЖЕРЕЛА: саме в нього клон і ляже.
        await EnsureVersionNumberFreeAsync(source.TemplateId, newVersion, ct).ConfigureAwait(false);

        var clonedFrom = source.Id;

        // ⛔ T2-02: зв'язки таблиць (Check/Rollup/…) не мають навігації з версії й
        // раніше мовчки губились при клоні. Читаються ДО `Prepare`: він скидає
        // ключі таблиць джерела, а зв'язок посилається на таблиці числом.
        var relationTemplates = await ReadRelationTemplatesAsync(source, ct).ConfigureAwait(false);

        // PM-09: прив'язки аркуша до дозволів теж не мають навігації з версії й посилаються на таблиці, колонки та
        // поле шапки числом, тож читаються ДО `Prepare` і називаються кодами.
        var bindingTemplates = await ReadBindingTemplatesAsync(source, ct).ConfigureAwait(false);

        // ⛔ A1-04: гранти посилаються на Id аркуша/таблиці/колонки, а `Prepare` ці Id скидає —
        // ідентичності запам'ятовуються ДО нього (аркуш, аркуш+таблиця, аркуш+таблиця+колонка за кодами).
        var grantSources = ReadGrantSources(source);

        var (clone, links) = TemplateVersionCloner.Prepare(source, newVersion, userId, utcNow);

        // ⛔ V-05: два збереження — одна транзакція. Формули посилаються на
        // колонки й рядки ЧИСЛОМ, а не навігацією, тож EF не може вставити їх
        // у тому самому пакеті, що й колонки (CK_Formula_Scope вимагає ключ
        // одразу). Спершу структура без формул, потім формули з новими
        // ключами. Без транзакції падіння другого кроку лишило б у базі
        // чернетку-сироту без формул — тобто «успішний» клон, який тихо
        // загубив обчислення.
        if (db.Database.CurrentTransaction is not null)
        {
            await SaveCloneAsync(clone, links, clonedFrom, relationTemplates, bindingTemplates, grantSources, userId, utcNow, ct).ConfigureAwait(false);
            return clone.Id;
        }

        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            await SaveCloneAsync(clone, links, clonedFrom, relationTemplates, bindingTemplates, grantSources, userId, utcNow, ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }).ConfigureAwait(false);

        return clone.Id;
    }

    /// <summary>
    /// Номер версії вільний у шаблоні; інакше <c>409 ECR-TMPL-0409</c> з ключем.
    /// </summary>
    /// <remarks>
    /// ⚠ Перевірка-передумова, а не заміна <c>UQ_TemplateVersion</c>: дві
    /// одночасні спроби з тим самим номером обидві її пройдуть, і друга впаде на
    /// індексі. Це гонитва двох адміністраторів над одним шаблоном — рідкісна, і
    /// її ціна (одна невдала спроба) нижча за блокування шаблону на час клону.
    /// ⛔ B158 (b2): падіння на індексі мапить <see cref="SaveMappingDuplicatesAsync"/> у ту саму відмову, що тут.
    /// </remarks>
    private async Task EnsureVersionNumberFreeAsync(int templateId, string versionNumber, CancellationToken ct)
    {
        if (await db.TemplateVersions
                .AnyAsync(v => v.TemplateId == templateId && v.Version == versionNumber, ct)
                .ConfigureAwait(false))
        {
            throw new Application.Errors.BusinessRuleException(
                "ECR-TMPL-0409", $"Version {versionNumber} already exists in this template.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0409.versionNumberTaken",
                    ["version"] = versionNumber,
                });
        }
    }

    /// <summary>Зв'язок джерела з таблицями, названими ідентичністю (аркуш + код), а не ключем.</summary>
    private sealed record RelationTemplate(
        string Code, TableRelationKind Kind, (string Sheet, string Table) Source, (string Sheet, string Table) Target,
        string MatchJson, string? MapJson, byte OnSourceChange, bool IsActive);

    private async Task<IReadOnlyList<RelationTemplate>> ReadRelationTemplatesAsync(
        TemplateVersion source, CancellationToken ct)
    {
        var identity = source.Sheets
            .SelectMany(s => s.Tables.Select(t => (t.Id, Key: (Sheet: s.Code, Table: t.Code))))
            .ToDictionary(x => x.Id, x => x.Key);

        var ids = identity.Keys.ToList();
        var relations = await db.TableRelations
            .AsNoTracking()
            .Where(r => ids.Contains(r.SourceTableDefId))
            .OrderBy(r => r.Code)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Зв'язок, чия таблиця лежить поза версією (старі дані), не переноситься:
        // сенсу в ньому для нової версії немає, а `UQ`/FK лише заважали б.
        return [.. relations
            .Where(r => identity.ContainsKey(r.TargetTableDefId))
            .Select(r => new RelationTemplate(
                r.Code, r.RelationKind, identity[r.SourceTableDefId], identity[r.TargetTableDefId],
                r.MatchJson, r.MapJson, r.OnSourceChange, r.IsActive))];
    }

    /// <summary>
    /// Код клонованого зв'язку: <c>UQ_TableRelationDef</c> — унікальність по ВСІЙ системі
    /// (міграція індексу — окрема задача під токен), тож клон не може зберегти код джерела.
    /// Додається суфікс <c>_v&lt;id нової версії&gt;</c>; сам код обрізається до 64 символів.
    /// ⛔ T3-07: попередній суфікс <c>_v&lt;id&gt;</c> (код уже від клона) знімається ПЕРЕД додаванням
    /// нового — інакше клон клона ніс <c>CHK1_v4_v5</c> і суфікси росли з кожним клонуванням.
    /// </summary>
    internal static string ClonedRelationCode(string code, int cloneVersionId)
    {
        code = PreviousCloneSuffix().Replace(code, string.Empty);
        var suffix = $"_v{cloneVersionId.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        return (code.Length + suffix.Length > 64 ? code[..(64 - suffix.Length)] : code) + suffix;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"_v\d+\z")]
    private static partial System.Text.RegularExpressions.Regex PreviousCloneSuffix();

    private void CloneTableRelations(TemplateVersion clone, IReadOnlyList<RelationTemplate> templates)
    {
        var ids = clone.Sheets
            .SelectMany(s => s.Tables.Select(t => (t.Id, Key: (Sheet: s.Code, Table: t.Code))))
            .ToDictionary(x => x.Key, x => x.Id);

        foreach (var t in templates)
        {
            if (!ids.TryGetValue(t.Source, out var sourceId) || !ids.TryGetValue(t.Target, out var targetId))
            {
                continue;
            }

            var relation = new TableRelationDef(
                EcrCode.Create(ClonedRelationCode(t.Code, clone.Id)), sourceId, targetId, t.Kind, t.MatchJson);
            relation.Update(sourceId, targetId, t.Kind, t.MatchJson, t.MapJson, t.OnSourceChange, t.IsActive);
            db.TableRelations.Add(relation);
        }
    }

    /// <summary>
    /// Прив'язка аркуша до дозволу (PM-09), названа ідентичністю: аркуш+таблиця, аркуш+таблиця+колонка, код поля шапки.
    /// Тип і таблиця типу дозволу від версії не залежать і переносяться ідентифікаторами.
    /// </summary>
    private sealed record BindingTemplate(
        string Code,
        (string Sheet, string Table) SheetTable,
        int PermitTypeDefId,
        int PermitTypeTableId,
        PermitBindingMode Mode,
        PermitSelectionRule SelectionRule,
        string? HeaderFieldCode,
        bool IsActive,
        IReadOnlyList<(PermitColumnRole Role, string PermitFieldCode, string SheetColumnCode, int Ordinal)> Columns);

    private async Task<IReadOnlyList<BindingTemplate>> ReadBindingTemplatesAsync(
        TemplateVersion source, CancellationToken ct)
    {
        var bindings = await db.PermitSheetBindings
            .AsNoTracking()
            .Include(b => b.Columns)
            .Where(b => b.TemplateVersionId == source.Id)
            .OrderBy(b => b.Code)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (bindings.Count == 0)
        {
            return [];
        }

        var tables = source.Sheets
            .SelectMany(s => s.Tables.Select(t => (t.Id, Key: (Sheet: s.Code, Table: t.Code))))
            .ToDictionary(x => x.Id, x => x.Key);
        var columns = source.Sheets
            .SelectMany(s => s.Tables.SelectMany(t => t.Columns))
            .ToDictionary(c => c.Id, c => c.Code);
        var headers = source.HeaderFields.ToDictionary(h => h.Id, h => h.Code);

        // Прив'язка, чия таблиця, колонка чи поле шапки лежать поза версією (старі дані), не переноситься: сенсу в ній для
        // нової версії немає.
        return
        [
            .. bindings
                .Where(b => tables.ContainsKey(b.SheetTableDefId)
                            && b.Columns.All(c => columns.ContainsKey(c.SheetColumnDefId))
                            && (b.HeaderFieldDefId is null || headers.ContainsKey(b.HeaderFieldDefId.Value)))
                .Select(b => new BindingTemplate(
                    b.Code,
                    tables[b.SheetTableDefId],
                    b.PermitTypeDefId,
                    b.PermitTypeTableId,
                    b.Mode,
                    b.SelectionRule,
                    b.HeaderFieldDefId is { } h ? headers[h] : null,
                    b.IsActive,
                    [.. b.Columns.Select(c => (c.Role, c.PermitFieldCode, columns[c.SheetColumnDefId], c.Ordinal))])),
        ];
    }

    /// <summary>
    /// Переносить прив'язки на таблиці, колонки й поле шапки КЛОНУ (PM-09). Код прив'язки унікальний по всій системі
    /// (<c>UQ_PermitSheetBinding_Code</c>), тому клон отримує той самий суфікс <c>_v&lt;id&gt;</c>, що й зв'язки таблиць.
    /// </summary>
    private void ClonePermitBindings(TemplateVersion clone, IReadOnlyList<BindingTemplate> templates)
    {
        if (templates.Count == 0)
        {
            return;
        }

        var tableIds = clone.Sheets
            .SelectMany(s => s.Tables.Select(t => (t.Id, Key: (Sheet: s.Code, Table: t.Code))))
            .ToDictionary(x => x.Key, x => x.Id);
        var columnIds = clone.Sheets
            .SelectMany(s => s.Tables.SelectMany(t => t.Columns.Select(c => (c.Id, Key: (Sheet: s.Code, Table: t.Code, Column: c.Code)))))
            .ToDictionary(x => x.Key, x => x.Id);
        var headerIds = clone.HeaderFields.ToDictionary(h => h.Code, h => h.Id, StringComparer.Ordinal);

        foreach (var t in templates)
        {
            if (!tableIds.TryGetValue(t.SheetTable, out var tableId)
                || (t.HeaderFieldCode is not null && !headerIds.ContainsKey(t.HeaderFieldCode)))
            {
                continue;
            }

            var binding = new PermitSheetBinding(
                EcrCode.Create(ClonedRelationCode(t.Code, clone.Id)),
                clone.Id,
                tableId,
                t.PermitTypeDefId,
                t.PermitTypeTableId,
                t.Mode,
                t.SelectionRule,
                t.HeaderFieldCode is null ? null : headerIds[t.HeaderFieldCode]);
            binding.SetActive(t.IsActive);

            foreach (var column in t.Columns)
            {
                binding.AddColumn(new PermitSheetBindingColumn(
                    column.Role,
                    EcrCode.Create(column.PermitFieldCode),
                    columnIds[(t.SheetTable.Sheet, t.SheetTable.Table, column.SheetColumnCode)],
                    column.Ordinal));
            }

            db.PermitSheetBindings.Add(binding);
        }
    }

    /// <summary>Ресурс джерела для копіювання грантів: вид, Id джерела й ідентичність за кодами.</summary>
    private sealed record GrantSource(ResourceKind Kind, int SourceId, string Sheet, string? Table, string? Column);

    private static List<GrantSource> ReadGrantSources(TemplateVersion source)
    {
        var result = new List<GrantSource>();
        foreach (var sheet in source.Sheets)
        {
            result.Add(new GrantSource(ResourceKind.Sheet, sheet.Id, sheet.Code, null, null));
            foreach (var table in sheet.Tables)
            {
                result.Add(new GrantSource(ResourceKind.Table, table.Id, sheet.Code, table.Code, null));
                result.AddRange(table.Columns.Select(
                    c => new GrantSource(ResourceKind.Column, c.Id, sheet.Code, table.Code, c.Code)));
            }
        }

        return result;
    }

    /// <summary>
    /// ⛔ A1-04: ресурсні гранти (Deny і дозволи) на аркуш/таблицю/колонку копіюються на нові Id клону
    /// за кодами — так само, як це робить перенос документа між версіями. Без цього Deny на колонку
    /// версії 1.0 мовчки не діяв на документ версії 1.1 (fail-open). Копіюється й дозвіл: рівень
    /// під рівнем проєкту теж звужує доступ.
    /// </summary>
    /// <remarks>
    /// ⛔ Копіюються ЛИШЕ звужувальні гранти: Deny і дозвіл рівня ≤ Read. Дозвіл вище Read (аркуш
    /// Approve, колонка Write) без <c>ProjectId</c> діє в усіх проєктах версії, які користувач бачить
    /// (ent7 P2-2, <c>EditRules.Effective</c>), тож копія могла б ПІДНЯТИ доступ на клоні без рішення
    /// людини; Read-дозвіл підняти не може (грант діє лише при проєктному ≥ Read, S2). Не скопійований
    /// дозвіл дає fail-closed для підвищення; відомий залишок — Allow &gt; Read, що звужував рівень
    /// проєкту (напр. Write під Manage), на клоні не діє: адміністратор видає його заново.
    ///
    /// ⚠ Профіль прав кешується за відбитком грантів ролі (count і max(Id)): нові рядки його
    /// змінюють, тож інвалідація не потрібна. Ресурс клону без відповідника за кодом неможливий
    /// (клон ідентичний джерелу); якби трапився — гранту просто немає, він нічого не відкриває.
    /// </remarks>
    private async Task CloneResourceGrantsAsync(
        TemplateVersion clone, IReadOnlyList<GrantSource> sources, CancellationToken ct)
    {
        var map = BuildCloneIdMap(clone, sources);

        var kinds = new[] { ResourceKind.Sheet, ResourceKind.Table, ResourceKind.Column };
        var ids = sources.Select(s => s.SourceId).Distinct().ToList();
        var grants = await db.ResourceGrants
            .AsNoTracking()
            .Where(g => kinds.Contains(g.ResourceKind) && ids.Contains(g.ResourceId)
                        && (g.IsDeny || g.Level <= GrantLevel.Read))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        db.ResourceGrants.AddRange(grants
            .Where(g => map.ContainsKey((g.ResourceKind, g.ResourceId)))
            .Select(g => new ResourceGrant(
                g.RoleId, g.ResourceKind, map[(g.ResourceKind, g.ResourceId)], g.Level, g.IsDeny)));
    }

    /// <summary>Id аркуша/таблиці/колонки джерела → Id відповідника в клоні (за кодами).</summary>
    private static Dictionary<(ResourceKind, int), int> BuildCloneIdMap(
        TemplateVersion clone, IReadOnlyList<GrantSource> sources)
    {
        var map = new Dictionary<(ResourceKind, int), int>();
        var cloneSheets = clone.Sheets.ToDictionary(s => s.Code);
        foreach (var src in sources)
        {
            if (!cloneSheets.TryGetValue(src.Sheet, out var sheet))
            {
                continue;
            }

            if (src.Table is null)
            {
                map[(src.Kind, src.SourceId)] = sheet.Id;
                continue;
            }

            var table = sheet.Tables.FirstOrDefault(t => t.Code == src.Table);
            if (table is null)
            {
                continue;
            }

            if (src.Column is null)
            {
                map[(src.Kind, src.SourceId)] = table.Id;
            }
            else if (table.Columns.FirstOrDefault(c => c.Code == src.Column) is { } column)
            {
                map[(src.Kind, src.SourceId)] = column.Id;
            }
        }

        return map;
    }

    /// <summary>
    /// PS-P1B: правила доступу до періоду — частина структури версії; клон копіює їх з
    /// перемапінгом аркуша, таблиці й колонки-джерела вікна (<c>SourceColumnDefId</c>) на Id клону.
    /// Без цього після клону лишалось правило першої версії (клон мовчки втрачав обмеження періоду).
    /// </summary>
    private async Task CloneAccessRulesAsync(
        TemplateVersion clone, int sourceVersionId, IReadOnlyList<GrantSource> sources, CancellationToken ct)
    {
        var map = BuildCloneIdMap(clone, sources);
        var rules = await db.PeriodAccessRules
            .AsNoTracking()
            .Where(r => r.TemplateVersionId == sourceVersionId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var rule in rules)
        {
            // Посилання, яке не вдалося перемапити, не лишається на джерело: правило з чужим
            // ключем діяло б на іншу версію.
            // ⛔ A1-02 (аудит 09.10c): і мовчки ВИКИДАТИ таке правило теж не можна. «Випадок неможливий» —
            // неправда: до A1-02 API приймало колонку-джерело SourceWindow іншої версії. Клон без правила
            // виглядав би повним, а обмеження періоду зникло б непомітно. Відмова з ключем і id правила —
            // адміністратор бачить, яке правило джерела зіпсоване; транзакція клону відкочується.
            if (rule.SheetDefId is { } s && !map.ContainsKey((ResourceKind.Sheet, s))
                || rule.TableDefId is { } t && !map.ContainsKey((ResourceKind.Table, t))
                || rule.SourceColumnDefId is { } c && !map.ContainsKey((ResourceKind.Column, c)))
            {
                throw new BusinessRuleException(
                    Domain.Errors.ErrorCodes.TemplateInvalid,
                    $"Правило доступу до періоду {rule.Id} версії {sourceVersionId} посилається на аркуш, таблицю " +
                    "чи колонку поза цією версією: клон не може його перенести, а мовчки загубити — не має права.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-TMPL-0422.cloneAccessRuleForeignRef",
                        ["ruleId"] = rule.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["versionId"] = sourceVersionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    });
            }

            db.PeriodAccessRules.Add(rule.CopyForClone(
                clone.Id,
                rule.SheetDefId is { } sh ? map[(ResourceKind.Sheet, sh)] : null,
                rule.TableDefId is { } tb ? map[(ResourceKind.Table, tb)] : null,
                rule.SourceColumnDefId is { } col ? map[(ResourceKind.Column, col)] : null));
        }
    }

    /// <summary>
    /// ⛔ D-13: прив'язки результатів методологій до колонок (<c>cfg.CalculationBinding</c>) — частина
    /// того, що колонка РАХУЄТЬСЯ. Вони посилаються на <c>ColumnDefId</c>/<c>TableDefId</c> числом і не
    /// мають навігації з версії, тож клон їх не бачив: обчислювані колонки клону лишалися без джерела,
    /// а повторний PUT прив'язки на клоні створював нову ВИМКНЕНУ (F-09 відхиляв її як невідому).
    /// Копіюється кожна прив'язка (з вимкненими й предикатом без змін) на колонку клону за кодами
    /// аркуш/таблиця/колонка — тією самою ідентичністю, що й гранти.
    /// </summary>
    /// <remarks>
    /// ⛔ Предикат (<c>MatchJson</c>) — плаский об'єкт, ключі якого — <c>ColumnDefId</c> рядком
    /// (<c>CalculatedCellOverlay</c> зіставляє їх через <c>MethodologyRuleMatcher</c> із колонками документа
    /// ТІЄЇ версії, на якій він живе). Тож ключі вихідної версії на клоні не збігалися б ніколи, і накладений
    /// результат мовчки зникав би. Тому числові ключі перемапляються на Id колонок клону (за кодами, тією самою
    /// <c>map</c>). Нечислові ключі й не-об'єкти лишаються як є: зіставлення з ними й так нічого не дає, а
    /// змінювати їх немає підстав.
    ///
    /// ⛔ Fail-closed: якщо числовий ключ не має відповідника в клоні, прибрати предикат НЕ можна — це
    /// розширило б прив'язку на всі рядки (змінило б семантику). Така прив'язка НЕ копіюється; її відсутність
    /// на клоні виявляє наявна перевірка <c>bindingsNotMapped</c> при переносі проєкту (D-13).
    ///
    /// ⚠ Правила й обов'язкові входи методології (<c>calc.MethodologyRule</c>, <c>MethodologyRequiredInput</c>)
    /// належать ВЕРСІЇ МЕТОДОЛОГІЇ, а не шаблону, і клоном шаблону не чіпаються: вони посилаються на
    /// <c>ColumnDefId</c> версії-джерела. ✎ C1: Id у сховищі навмисно лишаються (опублікована версія методології
    /// незмінна й діє для ОБОХ версій шаблону), а при читанні перекладаються на колонки версії документа за
    /// шляхом аркуш/таблиця/колонка (<c>MethodologyKeyLocalizer</c>). Перенос проєкту блокує
    /// <c>methodologyKeysNotMapped</c> лише для ключів, чия колонка втрачена в цільовій версії.
    /// </remarks>
    private async Task CloneCalculationBindingsAsync(
        TemplateVersion clone, IReadOnlyList<GrantSource> sources, CancellationToken ct)
    {
        var sourceColumns = sources.Where(s => s.Kind == ResourceKind.Column).ToList();
        if (sourceColumns.Count == 0)
        {
            return;
        }

        var cloneSheets = clone.Sheets.ToDictionary(s => s.Code);
        var map = new Dictionary<int, (int TableId, int ColumnId)>();
        foreach (var src in sourceColumns)
        {
            if (cloneSheets.TryGetValue(src.Sheet, out var sheet)
                && sheet.Tables.FirstOrDefault(t => t.Code == src.Table) is { } table
                && table.Columns.FirstOrDefault(c => c.Code == src.Column) is { IsDeleted: false } column)
            {
                map[src.SourceId] = (table.Id, column.Id);
            }
        }

        var ids = sourceColumns.Select(s => s.SourceId).ToList();
        var bindings = await db.CalculationBindings
            .AsNoTracking()
            .Where(b => ids.Contains(b.ColumnDefId))
            .OrderBy(b => b.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var columnMap = map.ToDictionary(p => p.Key, p => p.Value.ColumnId);
        foreach (var b in bindings)
        {
            if (!map.TryGetValue(b.ColumnDefId, out var target))
            {
                continue;
            }

            var match = RemapMatchJson(b.MatchJson, columnMap);
            if (match is null)
            {
                continue;
            }

            var copy = new CalculationBinding(target.TableId, target.ColumnId, b.MethodologyId, b.OutputCode, match);
            if (!b.IsActive)
            {
                copy.Update(match, isActive: false);
            }

            db.CalculationBindings.Add(copy);
        }
    }

    /// <summary>
    /// ✎ LAND-YEAR L0a: псевдоніми місячних входів методологій (<c>cfg.MonthInputAlias</c>) — як і прив'язки, посилаються
    /// на <c>TableDefId</c>/<c>ColumnDefId</c> числом без навігації з версії. Копіюються на таблицю й колонку клону за кодами
    /// аркуш/таблиця/колонка (тією самою ідентичністю, що й гранти та прив'язки).
    /// </summary>
    /// <remarks>
    /// Псевдонім, чия таблиця чи колонка в клоні відсутня (видалена), не копіюється: перевірка публікації
    /// (<c>PublishChecks.CheckMonthInputAliases</c>) відхилила б його однаково, а без цілі він нічого не дає.
    /// </remarks>
    private async Task CloneMonthInputAliasesAsync(
        TemplateVersion clone, IReadOnlyList<GrantSource> sources, CancellationToken ct)
    {
        var sourceTables = sources.Where(s => s.Kind == ResourceKind.Table).ToList();
        if (sourceTables.Count == 0)
        {
            return;
        }

        var tableIds = sourceTables.Select(s => s.SourceId).ToList();
        var aliases = await db.MonthInputAliases
            .AsNoTracking()
            .Where(a => tableIds.Contains(a.TableDefId))
            .OrderBy(a => a.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (aliases.Count == 0)
        {
            return;
        }

        var cloneSheets = clone.Sheets.ToDictionary(s => s.Code);
        TableDef? CloneTable(GrantSource src)
            => cloneSheets.TryGetValue(src.Sheet, out var sheet)
                ? sheet.Tables.FirstOrDefault(t => t.Code == src.Table && !t.IsDeleted)
                : null;

        var tableMap = new Dictionary<int, int>();
        foreach (var src in sourceTables)
        {
            if (CloneTable(src) is { } table)
            {
                tableMap[src.SourceId] = table.Id;
            }
        }

        var columnMap = new Dictionary<int, int>();
        foreach (var src in sources.Where(s => s.Kind == ResourceKind.Column))
        {
            if (CloneTable(src) is { } table
                && table.Columns.FirstOrDefault(c => c.Code == src.Column) is { IsDeleted: false } column)
            {
                columnMap[src.SourceId] = column.Id;
            }
        }

        foreach (var alias in aliases)
        {
            if (tableMap.TryGetValue(alias.TableDefId, out var tableId)
                && columnMap.TryGetValue(alias.ColumnDefId, out var columnId))
            {
                db.MonthInputAliases.Add(new MonthInputAlias(tableId, alias.Alias, alias.MonthNumber, columnId));
            }
        }
    }

    /// <summary>
    /// Переписує числові ключі предиката (<c>ColumnDefId</c> вихідної версії) на Id колонок клону.
    /// <c>null</c> — числовий ключ без відповідника: предикат переписати не можна, прив'язку не копіюємо.
    /// </summary>
    /// <param name="matchJson">Предикат прив'язки.</param>
    /// <param name="columnMap">Колонка вихідної версії → колонка клону.</param>
    public static string? RemapMatchJson(string matchJson, IReadOnlyDictionary<int, int> columnMap)
    {
        System.Text.Json.Nodes.JsonObject? source;
        try
        {
            source = System.Text.Json.Nodes.JsonNode.Parse(matchJson) as System.Text.Json.Nodes.JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return matchJson;
        }

        if (source is null
            || !source.Any(p => int.TryParse(
                p.Key, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _)))
        {
            return matchJson;
        }

        var result = new System.Text.Json.Nodes.JsonObject();
        foreach (var (key, value) in source)
        {
            var newKey = key;
            if (int.TryParse(key, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var id))
            {
                if (!columnMap.TryGetValue(id, out var cloneId))
                {
                    return null;
                }

                newKey = cloneId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            result[newKey] = value?.DeepClone();
        }

        return result.ToJsonString();
    }

    private async Task SaveCloneAsync(
        TemplateVersion clone, TemplateVersionCloner.CloneLinks links, int clonedFrom,
        IReadOnlyList<RelationTemplate> relationTemplates, IReadOnlyList<BindingTemplate> bindingTemplates,
        IReadOnlyList<GrantSource> grantSources, int userId, DateTime utcNow, CancellationToken ct)
    {
        db.TemplateVersions.Add(clone);
        await SaveMappingDuplicatesAsync(ct).ConfigureAwait(false);

        // D3: стилі належать ВЕРСІЇ (cfg.StyleDef.TemplateVersionId, UQ_StyleDef) — клонуються за кодом, а
        // посилання колонок/рядків/шапки таблиці перев'язуються на нові Id (спершу стилі потрібні в базі).
        var styleIds = await CloneStylesAsync(clone.Id, clonedFrom, ct).ConfigureAwait(false);
        TemplateVersionCloner.RelinkStyles(links, styleIds);

        db.FormulaDefs.AddRange(TemplateVersionCloner.Relink(links));
        CloneTableRelations(clone, relationTemplates);
        ClonePermitBindings(clone, bindingTemplates);
        await CloneResourceGrantsAsync(clone, grantSources, ct).ConfigureAwait(false);
        await CloneAccessRulesAsync(clone, clonedFrom, grantSources, ct).ConfigureAwait(false);
        await CloneCalculationBindingsAsync(clone, grantSources, ct).ConfigureAwait(false);
        await CloneMonthInputAliasesAsync(clone, grantSources, ct).ConfigureAwait(false);
        await CloneConditionalFormatsAsync(clone.Id, clonedFrom, ct).ConfigureAwait(false);
        await CloneSheetGroupRulesAsync(clone.Id, clonedFrom, ct).ConfigureAwait(false);
        SetClonedFrom(clone, clonedFrom);

        // W15z: перев'язки графа (групи, стилі, каскади, батьки) — set-based, а не UPDATE на кожен рядок з тригером.
        await TemplateCloneBulkRelink.ApplyAsync(db, ct).ConfigureAwait(false);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        // ✎ D-603: прив'язки комірок до PI — set-based після збереження (потрібні Id структури клону), та сама транзакція.
        await CopyCellBindingsAsync(clone.Id, clonedFrom, userId, utcNow, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// D3: копіює <c>cfg.StyleDef</c> версії-джерела у клон (той самий <c>Code</c>, повний вигляд) і зберігає їх,
    /// щоб отримати нові Id. Повертає мапу «Id стилю джерела → Id стилю клону».
    /// </summary>
    private async Task<IReadOnlyDictionary<int, int>> CloneStylesAsync(int cloneId, int sourceId, CancellationToken ct)
    {
        var sources = await db.StyleDefs
            .AsNoTracking()
            .Where(s => s.TemplateVersionId == sourceId)
            .OrderBy(s => s.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var copies = new List<(int SourceId, StyleDef Copy)>(sources.Count);
        foreach (var s in sources)
        {
            var copy = new StyleDef(cloneId, Domain.ValueObjects.EcrCode.Create(s.Code));
            copy.SetAppearance(
                s.FontName, s.FontSize, s.IsBold, s.IsItalic, s.ForegroundArgb, s.BackgroundArgb,
                s.BorderJson, s.HorizontalAlign, s.VerticalAlign, s.WrapText, s.NumberFormat);
            db.StyleDefs.Add(copy);
            copies.Add((s.Id, copy));
        }

        if (copies.Count == 0)
        {
            return new Dictionary<int, int>();
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return copies.ToDictionary(c => c.SourceId, c => c.Copy.Id);
    }

    /// <summary>
    /// Правила умовного форматування — частина структури: клон несе їх із собою
    /// (ФВ-2.7), інакше правила зникали б при кожній новій версії. Вони не мають
    /// навігації з <see cref="TemplateVersion"/>, тож копіюються окремо.
    /// </summary>
    private async Task CloneConditionalFormatsAsync(int cloneId, int sourceId, CancellationToken ct)
    {
        var source = await db.ConditionalFormatRules
            .AsNoTracking()
            .Where(r => r.TemplateVersionId == sourceId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // ⚠ CloneTo копіює ВСІ поля правила (область, таблиця, рядки, колонка-джерело, штрих): перелік полів
        // не дублюється тут, тож нове поле не загубиться при клоні версії.
        db.ConditionalFormatRules.AddRange(source.Select(r => r.CloneTo(cloneId)));
    }
    /// <summary>
    /// D-13: правила складу документа (<c>cfg.SheetGroupRule</c>) належать версії й посилаються на групи аркушів
    /// ТЕКСТОМ (<c>SheetGroup</c>/<c>TargetGroup</c> = <c>SheetDef.SheetGroup</c>), без Id аркуша/таблиці/колонки,
    /// тож ремап не потрібен — рядок копіюється як є. <c>cfg.RegistryRuleDef</c> сюди не належить: це правила
    /// довідника (<c>RegistryDefId</c>), а довідники не версіонуються.
    /// </summary>
    private async Task CloneSheetGroupRulesAsync(int cloneId, int sourceId, CancellationToken ct)
    {
        var source = await db.SheetGroupRules
            .AsNoTracking()
            .Where(r => r.TemplateVersionId == sourceId)
            .OrderBy(r => r.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        db.SheetGroupRules.AddRange(source.Select(r => new SheetGroupRule(
            cloneId, r.SheetGroup, r.RuleKind, r.TargetGroup)));
    }
    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Q-225: раніше `page.Cursor` НІКОЛИ не читався — лише `Take(page.
    /// Limit)`, тобто версія шаблону за 50-ту (дефолтний ліміт) була
    /// назавжди невидима через цей метод, без жодної помилки. Той самий
    /// патерн курсорної пагінації, що вже в сусідньому `ListTemplatesAsync`
    /// цього файлу: на один рядок більше за сторінку — виявити, чи є ще,
    /// без окремого `COUNT` по всій таблиці.
    /// </remarks>
    public async Task<PagedResult<TemplateVersionSummary>> ListVersionsAsync(
        int templateId, CursorRequest page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(page);

        var after = Cursor.Decode(page.Cursor);

        var rows = await db.TemplateVersions
            .AsNoTracking()
            .Where(v => v.TemplateId == templateId && v.Id > after)
            .OrderBy(v => v.Id)
            .Take(page.Limit + 1)
            .Select(v => new TemplateVersionSummary(
                v.Id, v.Version, v.Status, v.PresentationRevision, v.ClonedFromVersionId, v.PublishedAt)
            {
                Layout = v.Layout,
                WorkflowMode = v.WorkflowMode,
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var hasMore = rows.Count > page.Limit;
        var items = rows.Take(page.Limit).ToList();

        return new PagedResult<TemplateVersionSummary>(
            items, hasMore ? Cursor.Encode(items[^1].Id) : null, TotalCount: null);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Ліміт на шаблон — у SQL (корельований `Take` на шаблон дає
    /// `ROW_NUMBER() OVER (PARTITION BY TemplateId ...)`), а не в пам'яті:
    /// інакше один шаблон із тисячею версій тягнув би їх усі заради сотні.
    /// `GroupBy(...).SelectMany(g => g.Take(n))` EF не перекладає — звідси
    /// корень запиту від <c>Templates</c>.
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<TemplateVersionSummary>>> ListVersionsForTemplatesAsync(
        IReadOnlyCollection<int> templateIds, int perTemplateLimit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(templateIds);
        ArgumentOutOfRangeException.ThrowIfLessThan(perTemplateLimit, 1);

        if (templateIds.Count == 0)
        {
            return new Dictionary<int, IReadOnlyList<TemplateVersionSummary>>();
        }

        var ids = templateIds.Distinct().ToList();

        var rows = await db.Templates
            .AsNoTracking()
            .Where(t => ids.Contains(t.Id))
            .SelectMany(t => db.TemplateVersions
                .Where(v => v.TemplateId == t.Id)
                .OrderBy(v => v.Id)
                .Take(perTemplateLimit))
            .Select(v => new
            {
                v.TemplateId,
                Summary = new TemplateVersionSummary(
                    v.Id, v.Version, v.Status, v.PresentationRevision, v.ClonedFromVersionId, v.PublishedAt)
                {
                    Layout = v.Layout,
                    WorkflowMode = v.WorkflowMode,
                },
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .GroupBy(r => r.TemplateId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<TemplateVersionSummary>)[.. g.Select(r => r.Summary).OrderBy(s => s.Id)]);
    }

    /// <inheritdoc />
    public async Task<int> CreateTemplateAsync(
        string code,
        IReadOnlyDictionary<string, string> name,
        int userId,
        DateTime utcNow,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(name);

        if (await db.Templates.AnyAsync(t => t.Code == code, ct).ConfigureAwait(false))
        {
            throw new Application.Errors.BusinessRuleException(
                "ECR-TMPL-0409",
                $"Шаблон з кодом «{code}» уже існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0409.templateCodeTaken",
                    ["code"] = code,
                });
        }

        var template = new Template(
            Domain.ValueObjects.EcrCode.Create(code),
            new Domain.ValueObjects.LocalizedText(name.ToDictionary(StringComparer.Ordinal)),
            userId,
            utcNow);

        db.Templates.Add(template);
        await SaveMappingDuplicatesAsync(ct).ConfigureAwait(false);

        return template.Id;
    }

    /// <summary>
    /// ⛔ B158 (b1/b2): створення шаблону, версії й клону зберігає повз <see cref="UnitOfWork"/>, тож гонку двох
    /// однакових запитів (<c>UQ_Template_Code</c>, <c>UQ_TemplateVersion</c>) мапить тут — та сама відмова, що й
    /// перевірка-передумова, а не 500.
    /// </summary>
    private async Task SaveMappingDuplicatesAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (SqlConflict.IsUniqueConstraintViolation(ex))
        {
            if (TemplateDuplicateKeys.TryMap(ex) is { } mapped)
            {
                throw mapped;
            }

            throw;
        }
    }

    /// <inheritdoc />
    public async Task<PagedResult<TemplateSummary>> ListTemplatesAsync(
        CursorRequest page, string? query, IReadOnlyCollection<int> visibleProjectIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(visibleProjectIds);

        var after = Cursor.Decode(page.Cursor);

        var templates = db.Templates.AsNoTracking().Where(t => t.Id > after);

        var trimmed = query?.Trim();
        if (!string.IsNullOrEmpty(trimmed))
        {
            if (trimmed.Length > 100)
            {
                trimmed = trimmed[..100];
            }

            var codeLike = "%" + EscapeLike(trimmed) + "%";

            // ⚠ Два шаблони назви: як лежить у рядку (сід вставляє неекранованим) і як пише
            // `LocalizedText.ToJson` (не-ASCII як `\uXXXX`). `:"%` — після першого значення, а не
            // в ключі мови. Той самий прийом, що `ColumnDefSearchStore`.
            var rawLike = "%:\"%" + EscapeLike(trimmed) + "%";
            var jsonLike = "%:\"%" + EscapeLike(JsonText(trimmed)) + "%";

            var nameIds = db.Database.SqlQuery<int>($"""
                SELECT t.Id AS Value
                  FROM cfg.Template AS t
                 WHERE t.NameL10n LIKE {rawLike} ESCAPE '!' OR t.NameL10n LIKE {jsonLike} ESCAPE '!'
                """);

            templates = templates.Where(t =>
                EF.Functions.Like(t.Code, codeLike, "!") || nameIds.Contains(t.Id));
        }

        // Беремо на один більше за сторінку: так видно, чи є наступна, без
        // окремого COUNT по всій таблиці.
        var rows = await templates
            .OrderBy(t => t.Id)
            .Take(page.Limit + 1)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var hasMore = rows.Count > page.Limit;
        var pageRows = rows.Take(page.Limit).ToList();
        var templateIds = pageRows.Select(t => t.Id).ToList();

        // Агрегати лише по шаблонах сторінки: три запити на сторінку, а не по запиту на рядок.
        var versions = await db.TemplateVersions
            .AsNoTracking()
            .Where(v => templateIds.Contains(v.TemplateId))
            .Select(v => new
            {
                v.Id, v.TemplateId, v.Status, v.CreatedAt, v.CreatedByUserId, v.PublishedAt, v.DeprecatedAt,
                v.UpdatedAt,
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var versionIds = versions.Select(v => v.Id).ToList();

        // ⛔ Лише проєкти, де читач бачить документи; без цього число розкрило б чужі проєкти.
        var documentsByTemplate = new Dictionary<int, int>();
        if (visibleProjectIds.Count > 0 && versionIds.Count > 0)
        {
            var visible = visibleProjectIds as int[] ?? [.. visibleProjectIds];
            // ✎ B2 L1 (знахідки 12–13): документ живе на кількох версіях шаблону — чинна версія пари плюс версії зі шкали
            // проєкту (старі періоди після переносу «з місяця»); у підсумку шаблону він один раз (`Distinct` за документом).
            var onCurrent = db.Documents
                .AsNoTracking()
                .Join(
                    db.Projects.AsNoTracking(),
                    d => d.ProjectId,
                    p => p.Id,
                    // ✎ B74 P3 (D-576): версія ПАРИ проєкт × шаблон документа; без пари — версія проєкту, як доти.
                    (d, p) => new { DocumentId = d.Id, p.Id, TemplateVersionId = db.ProjectTemplates.Where(pt => pt.ProjectId == d.ProjectId && pt.TemplateId == d.TemplateId).Select(pt => (int?)pt.CurrentTemplateVersionId).FirstOrDefault() ?? p.TemplateVersionId });
            var onTimeline = db.Documents
                .AsNoTracking()
                .Join(
                    db.ProjectTemplateVersions.AsNoTracking(),
                    d => d.ProjectId,
                    t => t.ProjectId,
                    (d, t) => new { DocumentId = d.Id, Id = d.ProjectId, t.TemplateVersionId, d.TemplateId, TimelineTemplateId = t.TemplateId })
                .Where(x => x.TemplateId == null || x.TimelineTemplateId == x.TemplateId)
                .Select(x => new { x.DocumentId, x.Id, x.TemplateVersionId });
            documentsByTemplate = await onCurrent
                .Concat(onTimeline)
                .Where(x => visible.Contains(x.Id) && versionIds.Contains(x.TemplateVersionId))
                .Join(db.TemplateVersions.AsNoTracking(), x => x.TemplateVersionId, v => v.Id, (x, v) => new { v.TemplateId, x.DocumentId })
                .GroupBy(x => x.TemplateId)
                .Select(g => new { TemplateId = g.Key, Count = g.Select(x => x.DocumentId).Distinct().Count() })
                .ToDictionaryAsync(x => x.TemplateId, x => x.Count, ct)
                .ConfigureAwait(false);
        }

        // Найновіша чернетка кожного шаблону й ім'я її автора (D-86: відображуване ім'я, не логін).
        var drafts = versions
            .Where(v => v.Status == TemplateVersionStatus.Draft)
            .GroupBy(v => v.TemplateId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(v => v.Id).First());

        var authorIds = drafts.Values.Select(d => d.CreatedByUserId).Distinct().ToList();
        var authors = authorIds.Count == 0
            ? []
            : await db.Users
                .AsNoTracking()
                .Where(u => authorIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct)
                .ConfigureAwait(false);

        var items = pageRows.Select(t =>
        {
            var own = versions.Where(v => v.TemplateId == t.Id).ToList();
            var updated = own
                .SelectMany(v => new[]
                {
                    v.CreatedAt, v.PublishedAt ?? default, v.DeprecatedAt ?? default, v.UpdatedAt ?? default,
                })
                .Append(t.CreatedAt)
                .Max();

            drafts.TryGetValue(t.Id, out var draft);

            return new TemplateSummary(
                t.Id,
                t.Code,
                own.Count,
                t.NameL10n,
                !t.IsActive,
                documentsByTemplate.GetValueOrDefault(t.Id),
                updated,
                draft is null ? null : authors.GetValueOrDefault(draft.CreatedByUserId),
                draft?.CreatedAt,
                t.ArchivedAt,
                draft is null ? null : draft.UpdatedAt ?? draft.CreatedAt);
        }).ToList();

        return new PagedResult<TemplateSummary>(
            items, hasMore ? Cursor.Encode(items[^1].Id) : null, TotalCount: null);
    }

    private const char LikeEscape = '!';

    /// <summary>Екранує метасимволи <c>LIKE</c> (<c>%</c>, <c>_</c>, <c>[</c>, сам <c>!</c>).</summary>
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

    /// <summary>Рядок так, як його пише <c>LocalizedText.ToJson</c>, без лапок.</summary>
    private static string JsonText(string value)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(value);
        return json[1..^1];
    }

    /// <inheritdoc />
    public async Task<TemplateCard?> FindCardAsync(int templateId, CancellationToken ct)
    {
        var template = await db.Templates
            .AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == templateId, ct)
            .ConfigureAwait(false);

        if (template is null)
        {
            return null;
        }

        // Версії шаблону — одиниці-десятки, і з них рахуються ОБИДВА числа
        // (усього й опублікованих). Два `CountAsync` замість одного читання
        // дали б два звернення заради тієї самої вибірки.
        var versions = await db.TemplateVersions
            .AsNoTracking()
            .Where(v => v.TemplateId == templateId)
            .Select(v => new { v.Id, v.Status })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var versionIds = versions.Select(v => v.Id).ToList();

        // ⛔ Фільтр за версіями ЦЬОГО шаблону — те, заради чого лічильник
        // існує. Без нього числа були б загальними по базі: адміністратор
        // побачив би «документів 4 812» на шаблоні, де їх нуль, і не
        // заархівував би нічого й ніколи.
        var projects = await ProjectsOn(versionIds).CountAsync(ct).ConfigureAwait(false);

        // Документ прив'язаний до ПРОЄКТУ, а версію шаблону тримає проєкт —
        // той самий шлях, що вже ходить `HasDocumentsAsync` вище.
        var documents = await db.Documents
            .AsNoTracking()
            .Join(db.Projects.AsNoTracking(),
                  d => d.ProjectId,
                  p => p.Id,
                  // ✎ B74 P3 (D-576): версія ПАРИ проєкт × шаблон документа; без пари — версія проєкту, як доти.
                  (d, p) => new { d.ProjectId, d.TemplateId, Current = db.ProjectTemplates.Where(pt => pt.ProjectId == d.ProjectId && pt.TemplateId == d.TemplateId).Select(pt => (int?)pt.CurrentTemplateVersionId).FirstOrDefault() ?? p.TemplateVersionId })
            // ✎ B2 L1 (знахідки 12–13): документ лічиться раз — і за чинною версією, і за версією зі шкали проєкту.
            .CountAsync(x => versionIds.Contains(x.Current)
                             || db.ProjectTemplateVersions.Any(t => t.ProjectId == x.ProjectId
                                 && (x.TemplateId == null || t.TemplateId == x.TemplateId)
                                 && versionIds.Contains(t.TemplateVersionId)), ct)
            .ConfigureAwait(false);

        return new TemplateCard(
            template.Id,
            template.Code,
            template.NameL10n,
            template.IsActive,
            template.CreatedAt,
            new TemplateDependents(
                versions.Count,
                versions.Count(v => v.Status == Domain.Enums.TemplateVersionStatus.Published),
                projects,
                documents),
            template.SingleDocumentPerProject,
            template.YearEditWindow,
            // ✎ P-1129-ACCESS (AC-7): рядок без ліміту з булевим B151 — ліміт 1 (те саме правило, що при створенні).
            template.MaxDocumentsPerProject ?? (template.SingleDocumentPerProject ? 1 : null));
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<TemplateDuplicateDocument>> FindDuplicateDocumentsAsync(int templateId, CancellationToken ct)
        => FindDocumentsOverLimitAsync(templateId, 1, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<TemplateDuplicateDocument>> FindDocumentsOverLimitAsync(
        int templateId, int limit, CancellationToken ct)
    {
        _ = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException(
                "FindDuplicateDocumentsAsync called outside a transaction: the template flag lock would be released immediately.");

        // ⚠ READCOMMITTEDLOCK: під RCSI звичайне читання бачило б знімок до створення, що саме комітиться.
        // Шаблон документа — його власний TemplateId (створення ставить завжди, решту доповнює 99-epilogue; версію
        // проєкту не читаємо — сторож B74). Межа MaxDuplicateDocuments: відмові досить перших, кількість — окремо.
        var rows = await db.Database
            .SqlQuery<DuplicateRow>($"""
                SELECT d.ProjectId, d.Id AS DocumentId, p.Code AS ProjectCode, d.BusinessKey AS DocumentName
                FROM   doc.Document d WITH (READCOMMITTEDLOCK)
                JOIN   doc.Project p ON p.Id = d.ProjectId
                WHERE  d.TemplateId = {templateId}
                  AND  d.ProjectId IN (SELECT x.ProjectId
                                       FROM   doc.Document x WITH (READCOMMITTEDLOCK)
                                       WHERE  x.TemplateId = {templateId}
                                       GROUP BY x.ProjectId
                                       HAVING COUNT(*) > {limit})
                """)
            .OrderBy(r => r.ProjectId)
            .ThenBy(r => r.DocumentId)
            .Take(MaxDuplicateDocuments)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rows.Select(r => new TemplateDuplicateDocument(r.ProjectId, r.DocumentId, r.ProjectCode, r.DocumentName))];
    }

    /// <inheritdoc />
    public Task<int> SyncYearEditWindowRuleAsync(int templateId, bool enabled, CancellationToken ct)
    {
        var from = enabled ? ProjectTemplateRuleKind.Inherit : ProjectTemplateRuleKind.WholeWindowYearData;
        var to = enabled ? ProjectTemplateRuleKind.WholeWindowYearData : ProjectTemplateRuleKind.Inherit;
        return db.ProjectTemplates
            .Where(pt => pt.TemplateId == templateId
                         && pt.RuleKind == from
                         && db.Projects.Any(p => p.Id == pt.ProjectId
                                                 && p.PeriodKind == PeriodKind.Monthly
                                                 && p.Status != ProjectStatus.Archived))
            .ExecuteUpdateAsync(s => s.SetProperty(pt => pt.RuleKind, to), ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> FindMultiYearProjectsAsync(int templateId, CancellationToken ct)
    {
        var versionIds = await db.TemplateVersions.AsNoTracking()
            .Where(v => v.TemplateId == templateId)
            .Select(v => v.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return await ProjectsOn(versionIds)
            .Where(p => p.PeriodStart.Year != p.PeriodEnd.Year)
            .OrderBy(p => p.Id)
            .Select(p => p.Id)
            .Take(MaxDuplicateDocuments)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>Проєкти шаблону: основний або приєднаний (✎ B74 P3, D-576: <c>doc.ProjectTemplate</c>).</summary>
    private IQueryable<Project> ProjectsOn(List<int> versionIds)
        => db.Projects
            .AsNoTracking()
            .Where(p => versionIds.Contains(p.TemplateVersionId)
                        || db.ProjectTemplates.Any(pt => pt.ProjectId == p.Id && versionIds.Contains(pt.CurrentTemplateVersionId))
                        // ✎ B2 L1 (знахідки 12–13): і проєкти, де версія є у ШКАЛІ (старі періоди після переносу «з місяця»).
                        || db.ProjectTemplateVersions.Any(t => t.ProjectId == p.Id && versionIds.Contains(t.TemplateVersionId)));

    /// <summary>Скільки дублікатів найбільше повертає <see cref="FindDuplicateDocumentsAsync"/> (B151).</summary>
    internal const int MaxDuplicateDocuments = 500;

    /// <summary>Рядок запиту дублікатів (B151).</summary>
    internal sealed record DuplicateRow(int ProjectId, long DocumentId, string ProjectCode, string DocumentName);

    /// <inheritdoc />
    public async Task<Template?> FindTemplateAsync(int templateId, CancellationToken ct)
        => await db.Templates
            .FirstOrDefaultAsync(t => t.Id == templateId, ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<Template?> FindTemplateOfVersionAsync(int templateVersionId, CancellationToken ct)
        => await db.TemplateVersions
            .AsNoTracking()
            .Where(v => v.Id == templateVersionId)
            .Join(db.Templates.AsNoTracking(), v => v.TemplateId, t => t.Id, (_, t) => t)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<TemplateVersionName?> FindWithMonthColumnsAsync(IReadOnlyCollection<int> versionIds, CancellationToken ct)
        => await (
                from v in db.TemplateVersions.AsNoTracking()
                join t in db.Templates.AsNoTracking() on v.TemplateId equals t.Id
                where versionIds.Contains(v.Id)
                      && (from sheet in db.SheetDefs
                          join table in db.TableDefs on sheet.Id equals table.SheetDefId
                          join column in db.ColumnDefs on table.Id equals column.TableDefId
                          where sheet.TemplateVersionId == v.Id && column.IsMonthColumn
                                && !sheet.IsDeleted && !table.IsDeleted && !column.IsDeleted
                          select column.Id).Any()
                orderby v.Id
                select new TemplateVersionName(v.Id, t.Code, v.Version))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProjectName>> ListProjectsWithoutMonthsAsync(int templateVersionId, CancellationToken ct)
        => await ProjectsOn([templateVersionId])
            .Where(p => p.PeriodKind != PeriodKind.Monthly && p.PeriodKind != PeriodKind.Yearly && p.Status != ProjectStatus.Archived)
            .OrderBy(p => p.Id)
            .Select(p => new ProjectName(p.Id, p.Code))
            .Take(MaxNamedProjects)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <summary>One project is enough for a refusal; the rest are asked for only to find one the person may see.</summary>
    private const int MaxNamedProjects = 100;

    /// <inheritdoc />
    public async Task<int> ReplaceFormulaDependenciesAsync(
        int templateVersionId,
        IReadOnlyList<FormulaDependency> dependencies,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dependencies);

        // ⚠ Формули версії — межа заміни. Видаляти «всі залежності з
        // FormulaDefId у списку нових» було б помилкою: формула, яку з версії
        // прибрали, лишила б свої залежності назавжди.
        // ⚠ Навігацій між рівнями структури в моделі немає (вони односторонні
        // від батька до дітей), тому зв'язок збирається join'ами — так само,
        // як це робить решта сховища.
        var formulaIds = await (
                from formula in db.FormulaDefs.AsNoTracking()
                join table in db.TableDefs.AsNoTracking() on formula.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                where sheet.TemplateVersionId == templateVersionId
                select formula.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // ✎ hse400-direct-ref P2: ребро DOCVALUE несе код шаблону-джерела (видобувач бази не бачить) — id ставиться тут, одним
        // запитом на версію. Невідомий код (публікацію такого виразу вже відхиляє перевірка DOCVALUE) — ребра немає: CHECK
        // CK_FDep_SourceDocument не пустив би його без шаблону.
        var kept = dependencies.ToList();
        var sourceCodes = kept
            .Where(d => d.DependsOnKind == FormulaDependency.SourceDocumentKind && d.RowKey is not null)
            .Select(d => d.RowKey!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (sourceCodes.Count > 0)
        {
            var templateIds = (await db.Templates.AsNoTracking()
                    .Where(t => sourceCodes.Contains(t.Code))
                    .Select(t => new { t.Id, t.Code })
                    .ToListAsync(ct)
                    .ConfigureAwait(false))
                .ToDictionary(t => t.Code, t => t.Id, StringComparer.OrdinalIgnoreCase);
            kept.RemoveAll(d => d.DependsOnKind == FormulaDependency.SourceDocumentKind
                                && (d.RowKey is null || !templateIds.ContainsKey(d.RowKey)));
            foreach (var dependency in kept.Where(d => d.DependsOnKind == FormulaDependency.SourceDocumentKind))
            {
                dependency.BindSourceTemplate(templateIds[dependency.RowKey!]);
            }

            // ✎ no-hardcode PR3: таблиця / довідник R читання DOCVALUE — кодами з виразу → id.
            await SourceReadBinder.BindAsync(db, kept, ct).ConfigureAwait(false);
        }

        // Written now, while the version is a draft: TR_FormulaDependency_Immutable refuses the edges of a version that is published
        // already. What the publication has changed so far (the order of the formulas) goes first, for the same reason.
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        // Both as a set: with a trigger on the table EF sends a statement per edge, and the trigger runs for each of them inside the
        // publication's transaction, which holds both statements.
        await db.FormulaDependencies
            .Where(d => d.FormulaDefId != null && formulaIds.Contains(d.FormulaDefId.Value))
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);
        await InsertDependenciesAsync(kept, ct).ConfigureAwait(false);

        return kept.Count;
    }

    /// <summary>Adds the edges with one statement, in the order given.</summary>
    private async Task InsertDependenciesAsync(List<FormulaDependency> dependencies, CancellationToken ct)
    {
        if (dependencies.Count == 0)
        {
            return;
        }

        var json = System.Text.Json.JsonSerializer.Serialize(dependencies.Select((d, i) => new
        {
            N = i,
            d.SourceKind,
            d.FormulaDefId,
            d.BindingId,
            d.MethodologyVersionId,
            d.DependsOnKind,
            d.SourceTemplateId,
            d.TableDefId,
            d.RowKey,
            d.ColumnDefId,
            d.FilterJson,
            d.PeriodOffset,
            d.SortOrder,
            d.SourceTableKind,
            d.SourceTableDefId,
            d.SourceRegistryDefId,
            d.SourceRegistryField,
        }));

        // The texts are read as nvarchar(max): one too long for its column is an error, not a value cut or lost on the way.
        await db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO cfg.FormulaDependency
                   (SourceKind, FormulaDefId, BindingId, MethodologyVersionId, DependsOnKind, SourceTemplateId, TableDefId, RowKey, ColumnDefId,
                    FilterJson, PeriodOffset, SortOrder, SourceTableKind, SourceTableDefId, SourceRegistryDefId, SourceRegistryField)
            SELECT e.SourceKind, e.FormulaDefId, e.BindingId, e.MethodologyVersionId, e.DependsOnKind, e.SourceTemplateId, e.TableDefId, e.RowKey,
                   e.ColumnDefId, e.FilterJson, e.PeriodOffset, e.SortOrder, e.SourceTableKind, e.SourceTableDefId, e.SourceRegistryDefId,
                   e.SourceRegistryField
            FROM   OPENJSON({json}) WITH (
                       N int, SourceKind tinyint, FormulaDefId int, BindingId int, MethodologyVersionId int, DependsOnKind tinyint,
                       SourceTemplateId int, TableDefId int, RowKey nvarchar(max), ColumnDefId int, FilterJson nvarchar(max),
                       PeriodOffset smallint, SortOrder int, SourceTableKind tinyint, SourceTableDefId int, SourceRegistryDefId int,
                       SourceRegistryField nvarchar(max)) AS e
            ORDER BY e.N
            """,
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// L2b: граф версії читають КОЖНА задача перерахунку й кожен прохід fan-out, а він незмінний між публікаціями:
    /// на великому шаблоні (десятки тисяч залежностей) читання й матеріалізація коштували ~100–200 мс на задачу з
    /// ОДНІЄЮ зміненою коміркою. Тому список живе в кеші метаданих (<see cref="IMetadataCache.GetDerivedAsync{T}"/>) —
    /// з ключем ревізії версії і з тим самим скиданням (<c>Publish</c>, структурні правки), що й знімок. Єдиний, хто пише
    /// граф, — <see cref="ReplaceFormulaDependenciesAsync"/> у транзакції публікації; обробник скидає кеш ПІСЛЯ коміту.
    /// Без кешу метаданих (тести, що збирають сховище вручну) — читання напряму, як і раніше.
    /// </remarks>
    public async Task<IReadOnlyList<FormulaDependency>> ListFormulaDependenciesAsync(
        int templateVersionId, CancellationToken ct)
        => metadata is null
            ? await ReadFormulaDependenciesAsync(templateVersionId, ct).ConfigureAwait(false)
            : await metadata
                .GetDerivedAsync(
                    templateVersionId, DependenciesKind,
                    token => ReadFormulaDependenciesAsync(templateVersionId, token),
                    ct)
                .ConfigureAwait(false);

    private async Task<IReadOnlyList<FormulaDependency>> ReadFormulaDependenciesAsync(
        int templateVersionId, CancellationToken ct)
        => await (
                from dependency in db.FormulaDependencies.AsNoTracking()
                join formula in db.FormulaDefs.AsNoTracking()
                    on dependency.FormulaDefId equals formula.Id
                join table in db.TableDefs.AsNoTracking() on formula.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                where sheet.TemplateVersionId == templateVersionId
                orderby dependency.FormulaDefId, dependency.SortOrder
                select dependency)
            .ToArrayAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, DateTime>> ListFormulasReadingRegistriesAsync(
        int templateVersionId, IReadOnlyCollection<string> registryCodes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registryCodes);
        var codes = registryCodes.ToList();
        var reads = await (
                from use in db.RegistryUses.AsNoTracking()
                join registry in db.RegistryDefs.AsNoTracking() on use.RegistryDefId equals registry.Id
                join formula in db.FormulaDefs.AsNoTracking() on use.SourceId equals formula.Id
                where use.SourceKind == RegistryUse.TemplateFormulaSource
                      && codes.Contains(registry.Code)
                      && registry.DataChangedAt != null
                      && !formula.IsDeleted
                      && TableIdsOfVersion(templateVersionId).Contains(formula.TableDefId)
                group registry.DataChangedAt by formula.Id into changes
                select new { FormulaId = changes.Key, ChangedAt = changes.Max() })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return reads.ToDictionary(r => r.FormulaId, r => DateTime.SpecifyKind(r.ChangedAt!.Value, DateTimeKind.Utc));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PeriodAccessRuleDef>> ListPeriodAccessRulesAsync(
        int templateVersionId, CancellationToken ct)
        => await db.PeriodAccessRules
            .AsNoTracking()
            .Where(r => r.TemplateVersionId == templateVersionId)
            .OrderBy(r => r.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <summary>Ідентифікатори таблиць версії — основа всіх трьох запитів про зв'язки.</summary>
    /// <param name="templateVersionId">Версія.</param>
    /// <returns>Запит, що дає ідентифікатори таблиць версії.</returns>
    /// <remarks>
    /// ⚠ Один вираз на три виклики навмисно: шлях від таблиці до версії
    /// (<c>TableDef → SheetDef → TemplateVersion</c>) — саме те місце, де
    /// друга копія тихо забула б з'єднання і повернула б зв'язки чужої версії.
    /// </remarks>
    private IQueryable<int> TableIdsOfVersion(int templateVersionId)
        => db.TableDefs
             .AsNoTracking()
             .Join(db.SheetDefs.AsNoTracking(),
                   t => t.SheetDefId,
                   s => s.Id,
                   (t, s) => new { t.Id, s.TemplateVersionId })
             .Where(x => x.TemplateVersionId == templateVersionId)
             .Select(x => x.Id);

    /// <inheritdoc />
    public async Task<IReadOnlyList<TableRelationDef>> ListTableRelationsAsync(
        int templateVersionId, CancellationToken ct)
    {
        var tables = TableIdsOfVersion(templateVersionId);

        return await db.TableRelations
            .AsNoTracking()
            .Where(r => tables.Contains(r.SourceTableDefId))
            .OrderBy(r => r.Code)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<TableRelationDef?> FindTableRelationAsync(
        int templateVersionId, string code, CancellationToken ct)
    {
        // ⛔ МАТЕРІАЛІЗУЄМО ідентифікатори ОКРЕМИМ запитом, а не
        // вбудовуємо `TableIdsOfVersion(...)` як вкладений `IQueryable` у
        // `Contains`. EF Core визначає режим відстеження для ВСЬОГО
        // складеного дерева виразу одразу, а не по частинах: коли
        // `Contains` отримує НЕ звичайну колекцію, а IQueryable з власним
        // `AsNoTracking()` усередині (`TableIdsOfVersion` навмисно
        // AsNoTracking — вона лише перелічує ID, а не сутність, що
        // редагується), ця позначка мовчки поширюється на весь запит.
        // Наслідок був фатальний і без жодного видимого сліду: сутність
        // поверталася зі станом `Detached`, `Update(...)` мутував лише
        // відірваний від контексту об'єкт у пам'яті, а `SaveChangesAsync`
        // не бачив у ній жодної зміни — 200 OK з ехом нових значень при
        // повністю незмінному рядку в базі. Список (`ListTableRelationsAsync`)
        // цієї вади не має: там `AsNoTracking()` стоїть явно й навмисно.
        var tableIds = await TableIdsOfVersion(templateVersionId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return await db.TableRelations
            .Where(r => r.Code == code && tableIds.Contains(r.SourceTableDefId))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, string>> ListTableCodesAsync(
        int templateVersionId, CancellationToken ct)
    {
        var rows = await db.TableDefs
            .AsNoTracking()
            .Join(db.SheetDefs.AsNoTracking(),
                  t => t.SheetDefId,
                  s => s.Id,
                  (t, s) => new { t.Id, t.Code, s.TemplateVersionId })
            .Where(x => x.TemplateVersionId == templateVersionId)
            .Select(x => new { x.Id, x.Code })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.ToDictionary(x => x.Id, x => x.Code);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PublishedColumnType>> ListPublishedColumnTypesAsync(int templateId, CancellationToken ct)
        => await (
                from c in db.ColumnDefs.AsNoTracking()
                join t in db.TableDefs.AsNoTracking() on c.TableDefId equals t.Id
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                where v.TemplateId == templateId
                      && (v.Status == TemplateVersionStatus.Published || v.Status == TemplateVersionStatus.Deprecated)
                      && !c.IsDeleted && !t.IsDeleted && !s.IsDeleted
                select new PublishedColumnType(s.Code, t.Code, c.Code, c.DataType, v.Version))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<int?> FindPublishedVersionIdAsync(int templateId, CancellationToken ct)
        => await db.TemplateVersions.AsNoTracking()
            .Where(v => v.TemplateId == templateId && v.Status == TemplateVersionStatus.Published)
            .OrderByDescending(v => v.PublishedAt).ThenByDescending(v => v.Id)
            .Select(v => (int?)v.Id)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<MonthInputAlias>> ListMonthInputAliasesAsync(int templateVersionId, CancellationToken ct)
        => await (
                from a in db.MonthInputAliases.AsNoTracking()
                join t in db.TableDefs.AsNoTracking() on a.TableDefId equals t.Id
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                where s.TemplateVersionId == templateVersionId
                orderby a.Id
                select a)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task ReplaceMonthInputAliasesAsync(
        int templateVersionId, IReadOnlyList<MonthInputAlias> aliases, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(aliases);

        // ⚠ Видалення — одразу (ExecuteDelete у поточній транзакції), а не RemoveRange: новий набір може містити той самий
        // ключ UQ_MonthInputAlias (таблиця, ім'я, місяць), і порядок DELETE/INSERT одного SaveChanges тоді не гарантований.
        var tableIds =
            from t in db.TableDefs
            join s in db.SheetDefs on t.SheetDefId equals s.Id
            where s.TemplateVersionId == templateVersionId
            select t.Id;
        await db.MonthInputAliases
            .Where(a => tableIds.Contains(a.TableDefId))
            .ExecuteDeleteAsync(ct)
            .ConfigureAwait(false);

        db.MonthInputAliases.AddRange(aliases);
    }

    /// <inheritdoc />
    public async Task<int> ApplyPresentationAsync(
        int templateVersionId, IReadOnlyList<PresentationChange> changes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(changes);

        var connection = (SqlConnection)db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
        }

        var affected = 0;

        foreach (var change in changes)
        {
            // ⛔ Білий список, а не назва поля із запиту в тексті SQL. Клас
            // зміни перевіряє обробник, але сховище не має покладатися на
            // чужу перевірку: і назва поля, і тип сутності приходять із
            // мережі. Невідома пара — відмова, а не мовчазний пропуск:
            // мовчання тут означало б «патч застосовано», коли не застосовано
            // нічого, — рівно той дефект, від якого цей метод і з'явився.
            if (!PresentationColumns.TryGetValue((change.EntityType, change.Field), out var sql))
            {
                throw new BusinessRuleException(
                    "ECR-TMPL-0422",
                    $"Поле {change.EntityType}.{change.Field} не належить презентаційному шару.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-TMPL-0422.presentationFieldUnknown",
                        ["entityType"] = change.EntityType,
                        ["field"] = change.Field,
                    });
            }

            await using var command = connection.CreateCommand();
            if (db.Database.CurrentTransaction is { } tx)
            {
                command.Transaction = (SqlTransaction)tx.GetDbTransaction();
            }

            command.CommandText = sql;
            command.Parameters.AddWithValue("@id", change.EntityId);
            command.Parameters.AddWithValue("@version", templateVersionId);
            command.Parameters.AddWithValue("@value", (object?)change.Value ?? DBNull.Value);

            var rows = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            // ⚠ Нуль рядків — не «нічого не змінилося», а «сутності немає в
            // ЦІЙ версії». Ідентифікатор приходить із мережі, і мовчазний
            // нуль означав би, що патч чужої версії виглядає успішним.
            if (rows == 0)
            {
                throw new NotFoundException(
                    "ECR-TMPL-0404",
                    $"{change.EntityType} {change.EntityId} не належить версії {templateVersionId}.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-TMPL-0404.presentationTarget",
                        ["entityType"] = change.EntityType,
                        ["entityId"] = change.EntityId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["versionId"] = templateVersionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    });
            }

            affected += rows;
        }

        await EnsureHeaderGroupsValidAsync(templateVersionId, changes, ct).ConfigureAwait(false);

        return affected;
    }

    /// <summary>
    /// Дозволені презентаційні поля і те, як їх оновити.
    /// </summary>
    /// <remarks>
    /// ⛔ Кожен <c>UPDATE</c> обмежений ВЕРСІЄЮ через ланцюг належності:
    /// колонка → таблиця → аркуш → версія. Без цієї умови патч однієї версії
    /// міняв би підписи в будь-якій іншій, і власник другої не дізнався б
    /// про це ніяк.
    ///
    /// ⚠ Перелік збігається з <c>ChangeClassifier.PresentationFields</c> — і
    /// це навмисне дублювання в іншій формі: там перелік НАЗВ для рішення
    /// «чи дозволено», тут — відображення назви в колонку. Розбіжність між
    /// ними ловить сторож <c>Презентаційні_поля_мають_куди_записатися</c>.
    /// </remarks>
    private static readonly Dictionary<(string Entity, string Field), string>
        PresentationColumns = Build();

    private static Dictionary<(string, string), string> Build()
    {
        const string columnScope = """
            UPDATE c SET c.{0} = {1}
            FROM   cfg.ColumnDef c
            JOIN   cfg.TableDef t ON t.Id = c.TableDefId
            JOIN   cfg.SheetDef s ON s.Id = t.SheetDefId
            WHERE  c.Id = @id AND s.TemplateVersionId = @version;
            """;

        const string rowScope = """
            UPDATE r SET r.{0} = {1}
            FROM   cfg.RowDef r
            JOIN   cfg.TableDef t ON t.Id = r.TableDefId
            JOIN   cfg.SheetDef s ON s.Id = t.SheetDefId
            WHERE  r.Id = @id AND s.TemplateVersionId = @version;
            """;

        const string tableScope = """
            UPDATE t SET t.{0} = {1}
            FROM   cfg.TableDef t
            JOIN   cfg.SheetDef s ON s.Id = t.SheetDefId
            WHERE  t.Id = @id AND s.TemplateVersionId = @version;
            """;

        const string sheetScope = """
            UPDATE s SET s.{0} = {1}
            FROM   cfg.SheetDef s
            WHERE  s.Id = @id AND s.TemplateVersionId = @version;
            """;

        // ⚠ Значення приходить рядком і приводиться в SQL, а не в C#: тип
        // колонки знає база, і `TRY_CONVERT` тут дав би тихий `NULL` замість
        // відмови. Порожній рядок для числа — помилка виклику, і вона має
        // бути гучною.
        static string Text(string scope, string column) =>
            string.Format(System.Globalization.CultureInfo.InvariantCulture, scope, column, "@value");

        static string Int(string scope, string column) =>
            string.Format(System.Globalization.CultureInfo.InvariantCulture, scope, column, "CONVERT(int, @value)");

        static string Bit(string scope, string column) =>
            string.Format(System.Globalization.CultureInfo.InvariantCulture, scope, column, "CONVERT(bit, @value)");

        return new Dictionary<(string, string), string>()
        {
            [("ColumnDef", "HeaderL10n")] = Text(columnScope, "HeaderL10n"),
            [("ColumnDef", "Ordinal")] = Int(columnScope, "Ordinal"),
            [("ColumnDef", "DisplayFormat")] = Text(columnScope, "DisplayFormat"),
            [("ColumnDef", "IsHidden")] = Bit(columnScope, "IsHidden"),
            [("ColumnDef", "StyleId")] = Int(columnScope, "StyleId"),
            [("ColumnDef", "WidthPx")] = Int(columnScope, "WidthPx"),
            [("ColumnDef", "ShowTotal")] = Bit(columnScope, "ShowTotal"),
            [("ColumnDef", "HeaderGroupId")] = Int(columnScope, "HeaderGroupId"),
            [("RowDef", "LabelL10n")] = Text(rowScope, "LabelL10n"),
            [("RowDef", "Ordinal")] = Int(rowScope, "Ordinal"),
            [("RowDef", "StyleId")] = Int(rowScope, "StyleId"),
            [("SheetDef", "NameL10n")] = Text(sheetScope, "NameL10n"),
            [("SheetDef", "IsVisible")] = Bit(sheetScope, "IsVisible"),
            [("TableDef", "NameL10n")] = Text(tableScope, "NameL10n"),
            [("TableDef", "HeaderStyleId")] = Int(tableScope, "HeaderStyleId"),
        };
    }

    /// <summary>Проставляє <c>ClonedFromVersionId</c> — поле з приватним сетером.</summary>
    private static void SetClonedFrom(TemplateVersion clone, int sourceVersionId)
        => typeof(TemplateVersion)
            .GetProperty(nameof(TemplateVersion.ClonedFromVersionId))!
            .SetValue(clone, sourceVersionId);
}
