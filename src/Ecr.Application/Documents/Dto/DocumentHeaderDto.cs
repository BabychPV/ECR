// src/Ecr.Application/Documents/Dto/DocumentHeaderDto.cs
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.Dto;

/// <summary>Одне поле шапки документа разом із поточним значенням.</summary>
/// <param name="HeaderFieldDefId">Ідентифікатор поля у версії шаблону.</param>
/// <param name="Code">Код поля — адреса в <c>PATCH …/header</c>.</param>
/// <param name="Label">Підпис поля мовами каталогу.</param>
/// <param name="DataType">Тип даних поля.</param>
/// <param name="IsRequired">Обов'язковість заповнення.</param>
/// <param name="Value">
/// Поточне значення як «сире» значення CLR; <c>null</c> — поле не заповнене
/// (не розрізняє «ще не заповнили» і «явно стерли» — те саме спрощення,
/// що вже діє для <c>GET …/tables/{id}</c>).
/// </param>
/// <param name="LookupRegistryDefId">
/// Довідник поля — лише для <see cref="CellDataType.Lookup"/>, інакше
/// <c>null</c>. Той самий контракт, що <c>HeaderFieldDefDto</c>
/// (<c>GET …/template-versions/{id}/header-fields</c>): без цього поля
/// клієнт не може показати значення шапки повноцінним lookup-picker'ом,
/// як для Lookup-комірок сітки, — лише сире <c>ValueRegistryEntryId</c>.
/// ⚠ Людської назви обраного запису DTO НЕ несе: для звичайних
/// Lookup-комірок сітки (<c>RowDto.Cells</c>) такого поля теж немає —
/// клієнт резолвить назву сам через окремий виклик реєстру
/// (<c>LookupCellEditor</c> + <c>RegistryEntryDto[]</c>), тож вигадувати
/// новий формат саме тут означало б розійтися із симетрією.
/// </param>
public sealed record DocumentHeaderFieldDto(
    int HeaderFieldDefId,
    string Code,
    LocalizedText Label,
    CellDataType DataType,
    bool IsRequired,
    object? Value,
    int? LookupRegistryDefId = null);

/// <summary>Шапка документа: усі поля версії шаблону з поточними значеннями.</summary>
/// <param name="Fields">Поля в порядку <c>Ordinal</c>.</param>
/// <param name="Version">
/// Версія значень шапки — її клієнт повертає в <c>baseVersion</c> наступного
/// <c>PATCH</c>. Виводиться зі ЗНАЧЕНЬ (хеш), а не з колонки: у
/// <c>doc.DocumentHeaderValue</c> немає власного <c>rowversion</c>, а
/// <c>doc.Document.RowVersion</c> змінюється й від правки будь-якої комірки.
/// </param>
/// <param name="RecalculationJobs">
/// B35 W-2: задачі перерахунку, поставлені ЦІЄЮ правкою шапки (<c>PATCH</c>) — по одній на кожен період, куди
/// перерахунок має право писати (річний документ HSE401 — до 12). Порожньо — правка нічого не змінила або писати
/// нікуди; <c>null</c> — відповідь <c>GET</c> (читання задач не ставить).
/// </param>
/// <param name="TemplateVersionId">Template version of these fields; the client sends it back with the next <c>PATCH</c>.</param>
/// <remarks>
/// ⛔ Без цього поля клієнт не знав, коли формули над <c>HDR.*</c> перераховано: відповідь казала «збережено», а
/// обчислені комірки на екрані лишалися старими до F9. Тепер шапка стежить за кожною задачею тим самим слідкувачем,
/// що й сітка за <see cref="PatchCellsResponse.RecalculationJobId"/> (<c>followRecalculation</c>).
/// </remarks>
public sealed record DocumentHeaderDto(
    IReadOnlyList<DocumentHeaderFieldDto> Fields,
    string Version,
    IReadOnlyList<HeaderRecalculationJobDto>? RecalculationJobs = null,
    int? TemplateVersionId = null);

/// <summary>Задача перерахунку, поставлена правкою шапки (B35 W-2).</summary>
/// <param name="JobId">Задача: <c>GET /jobs/{jobId}</c> (у шляху — <c>encodeURIComponent</c>, id містить <c>#</c>).</param>
/// <param name="PeriodKey">Період задачі (<c>yyyyMM</c>); перерахунок адресує пару документ × період.</param>
public sealed record HeaderRecalculationJobDto(string JobId, int PeriodKey);

/// <summary>Пакетна зміна шапки документа.</summary>
/// <param name="Fields">Зміни полів; поле, якого немає в списку, не чіпається.</param>
/// <param name="BaseVersion">
/// Версія шапки (<c>version</c> з <c>GET …/header</c>), з якої почалася правка. Обов'язкова:
/// розбіжність із чинною — <c>409 ECR-DOC-0409</c>, а не мовчазне затирання
/// чужої правки (enterprise-аудит, <c>C2</c>).
/// </param>
/// <param name="TemplateVersionId">
/// Template version whose fields the page shows (<c>templateVersionId</c> of <c>GET …/header</c>). The document is on another one:
/// <c>409 ECR-DOC-4091</c> (<c>structureChanged</c>), nothing is written. Without the field the version is not compared.
/// </param>
public sealed record PatchDocumentHeaderRequest(
    IReadOnlyList<PatchHeaderField> Fields, string BaseVersion, int? TemplateVersionId = null);

/// <summary>
/// Зміна одного поля шапки. Той самий контракт, що <c>PatchCell</c> (R-B4):
/// <c>Value</c> заповнене — записати; <c>IsEmpty = true</c> — явна порожнеча;
/// обидва відсутні — поле в запиті помилкове (одне з двох обов'язкове).
/// </summary>
/// <param name="Code">Код поля.</param>
/// <param name="Value">Значення; ігнорується, коли <paramref name="IsEmpty"/> істинне.</param>
/// <param name="IsEmpty">Явна порожнеча.</param>
public sealed record PatchHeaderField(string Code, object? Value, bool IsEmpty = false);
