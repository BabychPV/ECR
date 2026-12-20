using Ecr.Api.Security;
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Calculations.Scripting.Migration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Ecr.Api.Controllers;

/// <summary>
/// Migration of existing methodologies to "ECR Script" on a live database (MS, plan 8.5): writing shadow texts from the
/// <c>pack</c> package and switching the engine of a version group. Right <c>Calculation.Publish</c>, every change is journaled.
/// </summary>
[ApiController]
[Route("api/v1/methodologies")]
[Authorize]
public sealed class MethodologyScriptMigrationController(
    ApplyScriptPackageHandler apply,
    SwitchScriptEngineHandler switchEngine,
    FinalizeFormulasHandler finalizeFormulas,
    ParityMethodologyScriptHandler parity,
    MethodologyVersionScope scope,
    ScriptRunGate gate) : ControllerBase
{
    /// <summary>
    /// Звіряє пакет <c>package.json</c> з базою й записує тіньові тексти. Право <c>Calculation.Publish</c>.
    /// </summary>
    /// <param name="request">Package: versions with text and source fingerprint.</param>
    /// <param name="dryRun"><c>true</c> - only check, write nothing.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Для кожної версії відбиток джерела перераховується З БАЗИ тим самим алгоритмом, що й в інструменті
    /// (<c>Fingerprint</c>); не збігся — відмова для цієї версії. Текст мусить компілюватися без діагностик, разом із
    /// перевірками оточення. Версії обробляються незалежно: відповідь перелічує статус кожної
    /// (<c>applied</c>, <c>wouldApply</c>, <c>refused</c> з ключем причини). Рушій версії не змінюється.
    /// </remarks>
    [HttpPost("script-migration/apply")]
    [ProducesResponseType<ApplyScriptPackageResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<ApplyScriptPackageResponse>> Apply(
        [FromBody] ApplyScriptPackageRequest request, [FromQuery] bool dryRun, CancellationToken ct)
        => Ok(await apply.HandleAsync(request, dryRun, ct).ConfigureAwait(false));

    /// <summary>
    /// Перемикає рушій групи опублікованих версій однією транзакцією. Право <c>Calculation.Publish</c>.
    /// </summary>
    /// <param name="request">Versions, engine (<c>Script</c> or <c>Formulas</c>), reason.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// На <c>Script</c>: у кожної версії є текст, що компілюється без діагностик, а склад, виведений зі скрипта
    /// (виходи з одиницею й ознакою «по речовинах», речовини, імпорти), збігається з наявним — інакше
    /// <c>422 switchChecksFailed</c> з переліком розбіжностей; бібліотека й усі її імпортери — в одному запиті
    /// (<c>422 switchGroupIncomplete</c> називає відсутні версії). Тоді записуються таблиці читання й залежності.
    /// На <c>Formulas</c>: просте перемикання, таблиці читання знімаються. Старі формули не видаляються.
    /// </remarks>
    [HttpPost("script-migration/switch")]
    [ProducesResponseType<SwitchScriptEngineResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SwitchScriptEngineResponse>> Switch(
        [FromBody] SwitchScriptEngineRequest request, CancellationToken ct)
        => Ok(await switchEngine.HandleAsync(request, ct).ConfigureAwait(false));

    /// <summary>
    /// ✎ P-1124-2: одноразове остаточне перенесення НЕ чинних версій (витіснених і чернеток) з формул на скрипт тим самим Id
    /// версії. Право <c>Calculation.Publish</c>.
    /// </summary>
    /// <param name="request">Versions with the hash of the proven text and the source of proof, reason.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Атомарно: будь-яка проблема (чинна версія, інший хеш, недоведена, не компілюється, інший склад) —
    /// <c>422 finalizeRefused</c>, нічого не змінено. Перед перемиканням вміст формул пишеться в журнал
    /// (<c>aud.PublicationEvent</c>, <c>scriptMigration.finalize</c>). Коли версій на формулах немає —
    /// <c>409 finalizeNothingLeft</c>.
    /// </remarks>
    [HttpPost("script-migration/finalize")]
    [ProducesResponseType<FinalizeFormulasResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<FinalizeFormulasResponse>> Finalize(
        [FromBody] FinalizeFormulasRequest request, CancellationToken ct)
        => Ok(await finalizeFormulas.HandleAsync(request, ct).ConfigureAwait(false));

    /// <summary>
    /// Паритет версії на документі: збережений (тіньовий) скрипт проти рушія формул на всіх таблицях документа за
    /// період, до яких прив'язана методологія. Право <c>Calculation.Publish</c> і доступ до документа.
    /// </summary>
    /// <param name="id">Methodology.</param>
    /// <param name="vid">Version.</param>
    /// <param name="request">Document and period.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Writes nothing. Exact comparison without tolerances: row selection, values, units, missing arguments,
    /// step errors. <c>mismatchCount = 0</c> with <c>targets &gt; 0</c> - the paths match on this data.
    /// </remarks>
    [HttpPost("{id:int}/versions/{vid:int}/script/parity")]
    [EnableRateLimiting(ScriptAuthoringRateLimitPolicy.PolicyName)] // PSS-21: the runs bucket, shared with preview
    [ProducesResponseType<ScriptParityDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<ScriptParityDto>> Parity(
        int id, int vid, [FromBody] ScriptParityRequestDto request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        await scope.RequireAsync(id, vid, ParityMethodologyScriptHandler.Permission, ct).ConfigureAwait(false);

        using var lease = await gate.EnterAsync(ct).ConfigureAwait(false);
        return Ok(await parity.HandleAsync(vid, request, ct).ConfigureAwait(false));
    }
}
