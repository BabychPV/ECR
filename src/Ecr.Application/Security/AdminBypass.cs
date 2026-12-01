// src/Ecr.Application/Security/AdminBypass.cs
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;

namespace Ecr.Application.Security;

/// <summary>Яку заборону обійшов адміністратор усього (AC-45, P-1130-ADMIN-LITERAL).</summary>
public enum AdminBypassKind
{
    /// <summary>Закритий період без перевідкриття.</summary>
    ClosedPeriod = 1,

    /// <summary>Явна заборона (<c>IsDeny</c>) на ресурс.</summary>
    Deny = 2,

    /// <summary>Заборона погоджувати власну роботу (AC-17, отримувач передачі).</summary>
    OwnWork = 3,

    /// <summary>Роль кроку маршруту погодження.</summary>
    StepRole = 4,

    /// <summary>Вікно доступу до періоду (ФВ-2.16, <c>ReadOnly</c>).</summary>
    AccessWindow = 5,
}

/// <summary>Один обхід: що обійдено і де.</summary>
/// <param name="Kind">Заборона.</param>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="SheetDefId">Аркуш; <c>0</c> — рішення рівня документа чи проєкту.</param>
/// <param name="PeriodKey">Період; <c>null</c> — рішення не про період.</param>
public readonly record struct AdminBypassNote(AdminBypassKind Kind, int ProjectId, int SheetDefId = 0, int? PeriodKey = null);

/// <summary>
/// Обходи адміністратора в межах одного запиту (scoped): рішення лише ДОПИСУЄ в пам'ять, подію пише
/// <see cref="AdminBypassRecorder"/> у транзакції дії. Читання (GET) журнал знімає з обліку — переглянути не означає обійти.
/// </summary>
public sealed class AdminBypassJournal
{
    private readonly HashSet<AdminBypassNote> _notes = [];
    private readonly HashSet<int> _closedPeriods = [];
    private bool _armed = true;

    /// <summary>Обходи, ще не записані в журнал безпеки.</summary>
    public IReadOnlyCollection<AdminBypassNote> Pending => _notes;

    /// <summary>Запит лише читає: рішення для показу обходом не є.</summary>
    public void Disarm()
    {
        _armed = false;
        _notes.Clear();
        _closedPeriods.Clear();
    }

    /// <summary>Дописує обхід (повтор того самого — один запис).</summary>
    /// <param name="note">Обхід.</param>
    public void Note(AdminBypassNote note)
    {
        if (_armed)
        {
            _notes.Add(note);
            if (note is { Kind: AdminBypassKind.ClosedPeriod, PeriodKey: { } closed })
            {
                _closedPeriods.Add(closed);
            }
        }
    }

    /// <summary>
    /// ✎ P-1201-LIMITS: чи обійшов цей запит закритий період <paramref name="periodKey"/>. ⚠ На відміну від
    /// <see cref="Pending"/> переживає <see cref="Clear"/>: Quartz ставить задачу правки вже ПІСЛЯ коміту дії.
    /// </summary>
    /// <param name="periodKey">Період.</param>
    public bool BypassedClosedPeriod(int periodKey) => _closedPeriods.Contains(periodKey);

    /// <summary>Записане прибирається — одна дія, одна подія.</summary>
    public void Clear() => _notes.Clear();
}

/// <summary>Пише обходи запиту ОДНІЄЮ подією безпеки.</summary>
/// <remarks>
/// ⛔ Результатна подія (C4): пишеться в транзакції самої дії, останнім оператором перед комітом
/// (<c>UnitOfWork.ExecuteInTransactionAsync</c>), тож відкат дії забирає й подію. Без обходів — жодного звернення до бази.
/// </remarks>
/// <param name="journal">Обходи запиту.</param>
/// <param name="audit">Журнал.</param>
/// <param name="clock">Годинник.</param>
/// <param name="currentUser">Автор дії.</param>
public sealed class AdminBypassRecorder(AdminBypassJournal journal, IAuditWriter audit, IClock clock, ICurrentUser currentUser)
{
    /// <summary>Тип події в <c>aud.SecurityEvent</c>.</summary>
    public const string EventType = "AdminBypass";

    /// <summary>Стеля областей в одній події (деталі; сам факт і види обходу — завжди).</summary>
    public const int MaxScopes = 50;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Обходи запиту.</summary>
    public AdminBypassJournal Journal => journal;

    /// <summary>Чи є що писати.</summary>
    public bool HasPending => journal.Pending.Count > 0 && currentUser.UserId is not null;

    /// <summary>Пише подію про всі ще не записані обходи; їх прибирає <see cref="Committed"/> після коміту.</summary>
    /// <param name="ct">Токен скасування.</param>
    public async Task WriteAsync(CancellationToken ct)
    {
        if (!HasPending || currentUser.UserId is not { } userId)
        {
            return;
        }

        var notes = journal.Pending
            .OrderBy(n => n.Kind).ThenBy(n => n.ProjectId).ThenBy(n => n.SheetDefId).ThenBy(n => n.PeriodKey)
            .ToList();
        await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    clock.UtcNow,
                    EventType,
                    TargetUserId: null,
                    TargetRoleId: null,
                    JsonSerializer.Serialize(
                        new
                        {
                            Bypass = notes.Select(n => n.Kind.ToString()).Distinct().ToArray(),
                            Scopes = notes.Take(MaxScopes)
                                .Select(n => new { Kind = n.Kind.ToString(), n.ProjectId, n.SheetDefId, n.PeriodKey })
                                .ToArray(),
                            ScopeCount = notes.Count,
                        },
                        Json),
                    userId,
                    CorrelationId()),
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>Дію закомічено: наступна транзакція запиту цих обходів удруге не пише.</summary>
    public void Committed() => journal.Clear();

    private string? CorrelationId()
    {
        try
        {
            return string.IsNullOrWhiteSpace(currentUser.CorrelationId) ? null : currentUser.CorrelationId;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
