// src/Ecr.Domain/Entities/External/SourceDeletion.cs
using Ecr.Domain.Abstractions;

namespace Ecr.Domain.Entities.External;

/// <summary>Що видаляється: з'єднання, сутність збору чи потік зовнішнього розрахунку (колонка «Feeds»).</summary>
public enum SourceDeletionKind : byte
{
    /// <summary>З'єднання <c>ext.DataSource</c> — разом з усіма своїми сутностями й потоками.</summary>
    DataSource = 1,

    /// <summary>Сутність збору <c>ext.SourceEntity</c> — разом із підлеглими сутностями й потоками, що її читають.</summary>
    SourceEntity = 2,

    /// <summary>Потік <c>calc.CalcSubject</c>.</summary>
    CalcSubject = 3,
}

/// <summary>Стан запису кошика.</summary>
public enum SourceDeletionState : byte
{
    /// <summary>Видалено м'яко: сховано, збір вимкнено; відновлюване до <see cref="SourceDeletion.PurgeAfter"/>.</summary>
    Deleted = 1,

    /// <summary>Фонове стирання почалося (порціями); відновлення вже неможливе, обрив продовжується з місця.</summary>
    Purging = 2,

    /// <summary>Дані стерто остаточно.</summary>
    Purged = 3,

    /// <summary>Відновлено в межах утримання.</summary>
    Restored = 4,

    /// <summary>
    /// ✎ L-рев'ю #1300 HIGH-1: стирання зупинено — за строк утримання з'явилось те, що блокує (погоджене, архів,
    /// <c>STREAMVALUE</c>); причина — <see cref="SourceDeletion.BlockedJson"/>. Щогодинний прохід перевіряє знову.
    /// </summary>
    PurgeBlocked = 5,
}

/// <summary>
/// ✎ integ-source-delete-cascade (рішення людини 17.12 «Кошик 30 днів + блок»): запис кошика — хто, коли, чому й що саме
/// видалив, що було вимкнено (для відновлення) і як іде фонове стирання.
/// </summary>
/// <remarks>
/// Рядок пише лише сховище видалення однією транзакцією з м'яким видаленням; стан змінюється відновленням або порціями
/// стирання (кожна порція — своя транзакція, <see cref="RowsPurged"/> росте з кожною).
/// </remarks>
public sealed class SourceDeletion : Entity<int>
{
    /// <summary>Найдовша причина.</summary>
    public const int MaxReasonLength = 500;

    private SourceDeletion() { }

    /// <summary>Новий запис кошика у стані <see cref="SourceDeletionState.Deleted"/>.</summary>
    /// <param name="kind">Вид об'єкта.</param>
    /// <param name="objectId">Об'єкт.</param>
    /// <param name="code">Код.</param>
    /// <param name="name">Назва.</param>
    /// <param name="deletedAt">Коли.</param>
    /// <param name="deletedByUserId">Хто.</param>
    /// <param name="reason">Причина.</param>
    /// <param name="impactHash">Хеш наслідків.</param>
    /// <param name="impactJson">Знімок наслідків.</param>
    /// <param name="snapshotJson">Що вимкнено.</param>
    /// <param name="purgeAfter">Не раніше коли стирати.</param>
    public SourceDeletion(
        SourceDeletionKind kind, int objectId, string code, string name, DateTime deletedAt, int deletedByUserId, string reason,
        string impactHash, string impactJson, string snapshotJson, DateTime purgeAfter)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        ArgumentException.ThrowIfNullOrWhiteSpace(impactHash);

        ObjectKind = kind;
        ObjectId = objectId;
        Code = code;
        Name = string.IsNullOrWhiteSpace(name) ? code : name;
        DeletedAt = deletedAt;
        DeletedByUserId = deletedByUserId;
        Reason = reason;
        ImpactHash = impactHash;
        ImpactJson = impactJson;
        SnapshotJson = snapshotJson;
        PurgeAfter = purgeAfter;
        State = SourceDeletionState.Deleted;
    }

    /// <summary>Чи можна відновити зараз: лише «видалено» і строк утримання не минув.</summary>
    /// <param name="utcNow">Зараз.</param>
    /// <remarks>Стирання, зупинене блоком ДО першої порції, нічого не стерло — його теж можна відновити.</remarks>
    public bool CanRestore(DateTime utcNow)
        => (State == SourceDeletionState.Deleted && utcNow < PurgeAfter)
           || (State == SourceDeletionState.PurgeBlocked && PurgeStartedAt is null);

    /// <summary>Записує задачу стирання.</summary>
    /// <param name="jobId">Задача.</param>
    public void AttachJob(string jobId) => JobId = jobId;

    /// <summary>Відновлено.</summary>
    /// <param name="utcNow">Коли.</param>
    /// <param name="userId">Хто.</param>
    public void MarkRestored(DateTime utcNow, int userId)
    {
        if (State != SourceDeletionState.Deleted && !(State == SourceDeletionState.PurgeBlocked && PurgeStartedAt is null))
        {
            throw new InvalidOperationException($"Відновити можна лише видалене, а стан — {State}.");
        }

        State = SourceDeletionState.Restored;
        BlockedAt = null;
        BlockedJson = null;
        RestoredAt = utcNow;
        RestoredByUserId = userId;
    }

    /// <summary>Стирання почалося (перша порція).</summary>
    /// <param name="utcNow">Коли.</param>
    /// <param name="rowsTotal">Скільки рядків на початку.</param>
    public void StartPurge(DateTime utcNow, long rowsTotal)
    {
        if (State == SourceDeletionState.Deleted)
        {
            State = SourceDeletionState.Purging;
            PurgeStartedAt = utcNow;
            RowsTotal = rowsTotal;
        }
    }

    /// <summary>Порція стерта.</summary>
    /// <param name="rows">Скільки рядків.</param>
    public void AddPurged(long rows) => RowsPurged += rows;

    /// <summary>Стирання завершено.</summary>
    /// <param name="utcNow">Коли.</param>
    public void MarkPurged(DateTime utcNow)
    {
        State = SourceDeletionState.Purged;
        PurgedAt = utcNow;
        RowsTotal = Math.Max(RowsTotal, RowsPurged);
    }

    /// <summary>Вид об'єкта.</summary>
    public SourceDeletionKind ObjectKind { get; private set; }

    /// <summary>Ідентифікатор об'єкта у своїй таблиці.</summary>
    public int ObjectId { get; private set; }

    /// <summary>Код об'єкта на момент видалення.</summary>
    public string Code { get; private set; } = null!;

    /// <summary>Назва, яку людина набрала для підтвердження.</summary>
    public string Name { get; private set; } = null!;

    /// <summary>Коли видалено (UTC).</summary>
    public DateTime DeletedAt { get; private set; }

    /// <summary>Хто видалив.</summary>
    public int DeletedByUserId { get; private set; }

    /// <summary>Причина (у журналі безпеки теж).</summary>
    public string Reason { get; private set; } = null!;

    /// <summary>Хеш переліку наслідків, який людина бачила й підтвердила.</summary>
    public string ImpactHash { get; private set; } = null!;

    /// <summary>Знімок наслідків (лічильники, групи) на момент видалення, JSON.</summary>
    public string ImpactJson { get; private set; } = null!;

    /// <summary>Що було вимкнено видаленням (для відновлення), JSON.</summary>
    public string SnapshotJson { get; private set; } = null!;

    /// <summary>Не раніше цього моменту фонове завдання стирає дані.</summary>
    public DateTime PurgeAfter { get; private set; }

    /// <summary>Задача стирання; <c>null</c> — ще не поставлена.</summary>
    public string? JobId { get; private set; }

    /// <summary>Стан.</summary>
    public SourceDeletionState State { get; private set; }

    /// <summary>Скільки рядків стерто.</summary>
    public long RowsPurged { get; private set; }

    /// <summary>Скільки рядків було на початку стирання.</summary>
    public long RowsTotal { get; private set; }

    /// <summary>Коли почалося стирання.</summary>
    public DateTime? PurgeStartedAt { get; private set; }

    /// <summary>Коли стирання завершилось.</summary>
    public DateTime? PurgedAt { get; private set; }

    /// <summary>Коли стирання зупинив блок; <c>null</c> — не зупинено.</summary>
    public DateTime? BlockedAt { get; private set; }

    /// <summary>Що блокує стирання (<c>{ key, items }</c>), JSON; <c>null</c> — не зупинено.</summary>
    public string? BlockedJson { get; private set; }

    /// <summary>Коли відновлено.</summary>
    public DateTime? RestoredAt { get; private set; }

    /// <summary>Хто відновив.</summary>
    public int? RestoredByUserId { get; private set; }
}
