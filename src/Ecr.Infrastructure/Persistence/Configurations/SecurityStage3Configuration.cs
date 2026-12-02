using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>Конфігурація <see cref="RolePermission"/>.</summary>
/// <remarks>
/// Ключ складений із <c>RoleId</c> і коду права: сурогат тут нічого не додав би,
/// а дозволив би вставити ту саму пару двічі.
/// </remarks>
public sealed class RolePermissionConfiguration : IEntityTypeConfiguration<RolePermission>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<RolePermission> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("RolePermission", "sec");
        builder.HasKey(x => new { x.RoleId, x.PermissionCode }).HasName("PK_RolePermission");
        builder.Property(x => x.PermissionCode).HasMaxLength(64).IsRequired();

        builder.HasOne<Role>().WithMany().HasForeignKey(x => x.RoleId)
               .HasConstraintName("FK_RolePerm_Role");
        builder.HasOne<Permission>().WithMany().HasForeignKey(x => x.PermissionCode)
               .HasConstraintName("FK_RolePerm_Perm");
    }
}

/// <summary>Конфігурація <see cref="RoleAssignment"/>.</summary>
/// <remarks>
/// ⚠ Повертається в модель на Етапі 3 (<c>Q-042</c>). До цього була вилучена:
/// у сутності бракувало <c>PrincipalSid</c>, і ФВ-6.15 — «основний спосіб
/// призначення для доменних користувачів — на AD-групу» — була нездійсненною
/// за побудовою.
/// </remarks>
public sealed class RoleAssignmentConfiguration : IEntityTypeConfiguration<RoleAssignment>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<RoleAssignment> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("RoleAssignment", "sec", t => t.HasCheckConstraint(
            "CK_RoleAssign_Principal",
            // Рівно один адресат: або особа, або група. Обидва разом зробили б
            // призначення двозначним, жоден — «нічиїм».
            "(UserId IS NOT NULL AND PrincipalSid IS NULL) OR " +
            "(UserId IS NULL AND PrincipalSid IS NOT NULL)"));

        builder.HasKey(x => x.Id);
        builder.Property(x => x.PrincipalSid).HasMaxLength(200);
        builder.Property(x => x.ScopeJson);

        builder.HasOne<Role>().WithMany().HasForeignKey(x => x.RoleId)
               .HasConstraintName("FK_RoleAssign_Role");
        // Навігація, а не голий ключ: без неї EF не підставить UserId
        // для користувача, якого ще не збережено, і призначення довелося б
        // записувати другою транзакцією.
        builder.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId)
               .HasConstraintName("FK_RoleAssign_User");

        // ⛔ Q-222: були прості неунікальні індекси — 02a-db-schema.md вимагає
        // УНІКАЛЬНІСТЬ, двома ФІЛЬТРОВАНИМИ індексами, а не одним складеним
        // UNIQUE(UserId, RoleId): з NULL-адресатом (одна з двох колонок завжди
        // NULL, CK_RoleAssign_Principal) звичайний складений UNIQUE дублікати
        // не ловить узагалі — SQL Server трактує NULL як унікальне значення.
        // Без цього ту саму роль можна було призначити тому самому
        // користувачу/групі двічі: єдиним захистом лишався процедурний
        // "видалити й вставити знову" в UserStore.cs, без жодної перевірки.
        builder.HasIndex(x => new { x.UserId, x.RoleId })
               .IsUnique()
               .HasFilter("[UserId] IS NOT NULL")
               .HasDatabaseName("UQ_RoleAssignment_User");

        builder.HasIndex(x => new { x.PrincipalSid, x.RoleId })
               .IsUnique()
               .HasFilter("[PrincipalSid] IS NOT NULL")
               .HasDatabaseName("UQ_RoleAssignment_Sid");
    }
}

/// <summary>Конфігурація <see cref="LoginAttempt"/>.</summary>
public sealed class LoginAttemptConfiguration : IEntityTypeConfiguration<LoginAttempt>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<LoginAttempt> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("LoginAttempt", "sec");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.UserName).HasMaxLength(200).IsRequired();
        builder.Property(x => x.Provider).HasConversion<byte>();
        builder.Property(x => x.IpAddress).HasMaxLength(64);
        builder.Property(x => x.FailReason).HasMaxLength(200);

        // ⚠ Немає зовнішнього ключа на sec.User — навмисно: спроба під
        // неіснуючим іменем має записатися так само, як під справжнім. Інакше
        // підбір імен не лишав би сліду.
        builder.HasIndex(x => new { x.UserName, x.AttemptedAt })
               .IsDescending(false, true)
               .HasDatabaseName("IX_LoginAttempt_User");
    }
}

/// <summary>Конфігурація <see cref="RevokedSession"/> (PT2-1).</summary>
public sealed class RevokedSessionConfiguration : IEntityTypeConfiguration<RevokedSession>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<RevokedSession> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("RevokedSession", "sec");
        builder.HasKey(x => x.Id);

        // Ідентифікатор сеансу приходить із cookie, база його не генерує.
        builder.Property(x => x.Id).HasColumnName("SessionId").ValueGeneratedNever();
        builder.Property(x => x.RevokedAt).HasPrecision(3);
        builder.Property(x => x.ExpiresAt).HasPrecision(3);
        builder.Property(x => x.Reason).HasMaxLength(32).IsRequired();

        // ⚠ Без зовнішнього ключа на sec.User: рядок короткоживучий (до 12 год) і не має заважати видаленню запису.
        // Індекс — для прибирання прострочених рядків.
        builder.HasIndex(x => x.ExpiresAt).HasDatabaseName("IX_RevokedSession_ExpiresAt");
    }
}

/// <summary>Конфігурація <see cref="ApprovalRoute"/>.</summary>
public sealed class ApprovalRouteConfiguration : IEntityTypeConfiguration<ApprovalRoute>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ApprovalRoute> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("ApprovalRoute", "wf");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.LocalizedText(x => x.NameL10n);
        builder.Property(x => x.IsActive).HasDefaultValue(true, "DF_AR_Act");
        builder.HasIndex(x => x.Code).IsUnique().HasDatabaseName("UQ_ApprovalRoute");

        // ⚠ Обчислювана властивість: у базі її немає і бути не має —
        // збережений пріоритет розійшовся б з областю дії при першій правці.
        builder.Ignore(x => x.Specificity);
        builder.Ignore(x => x.AllowsGeneralApprover);

        // ⛔ Друга половина області дії маршруту (`ФВ-5.17`). FK на проєкт, а
        // не просто число: маршрут неіснуючого проєкту — це маршрут, який
        // ніколи не спрацює, і знайшли б його лише тоді, коли документ не
        // затверджується.
        builder.HasOne<Domain.Entities.Documents.Project>()
               .WithMany()
               .HasForeignKey(x => x.ProjectId)
               .HasConstraintName("FK_AR_Project");

        // ✎ B155: маршрут ШАБЛОНУ (усі версії) — FK з тієї самої причини, що й проєкт; видалення шаблону з маршрутом
        // відмовляє (Restrict), а не мовчки лишає маршрут без адресата.
        builder.HasOne<Domain.Entities.Configuration.Template>()
               .WithMany()
               .HasForeignKey(x => x.TemplateId)
               .OnDelete(DeleteBehavior.Restrict)
               .HasConstraintName("FK_AR_Template");

        // ⚠ Індекс саме за областю дії: резолюція маршруту — запит виду
        // «ProjectId = @p OR ProjectId IS NULL», і він виконується на КОЖНЕ
        // подання та затвердження. ✎ B155: + шаблон.
        builder.HasIndex(x => new { x.ProjectId, x.TemplateId, x.TemplateVersionId })
               .HasDatabaseName("IX_ApprovalRoute_Scope");

        // ✎ B155: один маршрут на область налаштування (проєкт?, шаблон?) без версії — NULL рівні між собою в
        // унікальному індексі SQL Server, тож і типовий маршрут майданчика (NULL, NULL) лише один.
        builder.HasIndex(x => new { x.ProjectId, x.TemplateId })
               .IsUnique()
               .HasFilter("[TemplateVersionId] IS NULL")
               .HasDatabaseName("UQ_AR_Scope");

        // ⚠ Поведінка видалення НЕ перевизначається: у базі `FK_AS_Route`
        // оголошений `Restrict` ще від Етапу 3, і модель має казати те саме.
        // Кроки прибирає явно `WorkflowStore.RemoveStepsAsync` —
        // покластися на те, що EF сам розбереться з відв'язаними дітьми, не
        // вийшло: він відмовляється зберігати зміни взагалі
        // («the association … has been severed»), і замінити маршрут стало б
        // неможливо. Знайдено тестом на РЕАЛЬНІЙ базі; тест обробника зі
        // заглушкою-сховищем цього не бачить за побудовою.
        builder.HasMany(x => x.Steps).WithOne().HasForeignKey(x => x.ApprovalRouteId)
               .HasConstraintName("FK_AS_Route");
    }
}

/// <summary>Конфігурація <see cref="ApprovalStep"/>.</summary>
public sealed class ApprovalStepConfiguration : IEntityTypeConfiguration<ApprovalStep>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ApprovalStep> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("ApprovalStep", "wf");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.IsOptional).HasDefaultValue(false, "DF_AS_Opt");
        builder.HasIndex(x => new { x.ApprovalRouteId, x.Ordinal })
               .IsUnique().HasDatabaseName("UQ_ApprovalStep");
    }
}

/// <summary>Конфігурація <see cref="ValidationResult"/>.</summary>
public sealed class ValidationResultConfiguration : IEntityTypeConfiguration<ValidationResult>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ValidationResult> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("ValidationResult", "wf");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.MessagesJson).IsRequired();

        builder.HasOne<Domain.Entities.Documents.Document>().WithMany()
               .HasForeignKey(x => x.DocumentId).HasConstraintName("FK_VRes_Doc");

        builder.HasIndex(x => new { x.DocumentId, x.PeriodKey, x.RunAt })
               .HasDatabaseName("IX_ValidationResult_Doc");
    }
}

/// <summary>Конфігурація <see cref="SubmissionSnapshot"/>.</summary>
/// <remarks>
/// ⚠ Таблиця живе у схемі <c>calc</c>, але створюється на Етапі 3 разом із
/// поданням: без неї подання неможливе, а без подання Етап 3 не закривається.
/// Решта <c>calc.*</c> лишається на Етап 4 — вона про розрахунки, а не про
/// робочий процес.
/// </remarks>
public sealed class SubmissionSnapshotConfiguration : IEntityTypeConfiguration<SubmissionSnapshot>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<SubmissionSnapshot> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("SubmissionSnapshot", "calc");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.MethodologyVersionsJson).IsRequired();
        builder.Property(x => x.PayloadJson).IsRequired();
        builder.Property(x => x.ContentHash).HasMaxLength(32).IsRequired();

        builder.HasOne<Domain.Entities.Documents.Document>().WithMany()
               .HasForeignKey(x => x.DocumentId).HasConstraintName("FK_SS_Doc");

        // Зрізи накопичуються, і читають їх завжди по трійці «документ × аркуш
        // × період» від найновішого (ФВ-9.17).
        // RS: зріз копії окремий — SheetCopyId перед SubmittedAt (рівність, потім порядок). Без FK: зрізи
        // незмінні й переживають видалення копії (Q2).
        builder.HasIndex(x => new { x.DocumentId, x.SheetDefId, x.PeriodKey, x.SheetCopyId, x.SubmittedAt })
               .IsDescending(false, false, false, false, true)
               .HasDatabaseName("IX_SubmissionSnapshot_Sheet");
    }
}
