using Ecr.Domain.Entities.Security;
using Ecr.Domain.Entities.Workflow;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Ecr.Infrastructure.Persistence.Configurations;

/// <summary>Конфігурація <see cref="User"/>.</summary>
/// <remarks>
/// ⚠ <c>SecurityStamp</c> перевіряється на кожен запит: саме він робить
/// відкликання ролі негайним, а не «через 8 годин» (ФВ-6.4).
/// Пароль і його хеш не потрапляють у жоден лог і в жодну відповідь (ФВ-6.11).
/// </remarks>
public sealed class UserConfiguration : IEntityTypeConfiguration<User>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<User> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("User", "sec", t => t.HasCheckConstraint(
            "CK_User_Provider",
            "(Provider = 0 AND WindowsSid IS NOT NULL AND PasswordHash IS NULL) OR " +
            "(Provider = 1 AND PasswordHash IS NOT NULL AND WindowsSid IS NULL)"));
        builder.HasKey(x => x.Id);
        builder.Property(x => x.UserName).HasMaxLength(200).IsRequired();

        // ⚠ Значення за замовчуванням у БАЗІ, а не лише в моделі: рядки, що
        // існували до появи колонки, мають отримати `0`, а не `NULL` (`D-125`).
        builder.Property(x => x.ReceivesAlerts).HasDefaultValue(false);
        builder.Property(x => x.DisplayName).HasMaxLength(200).IsRequired();
        builder.Property(x => x.Email).HasMaxLength(User.EmailMaxLength);

        // ✎ integ-ad-email (16.12): адреса прийшла з AD (оновлюється синхронізацією) чи введена вручну (не чіпається).
        builder.Property(x => x.EmailFromDirectory);
        builder.Property(x => x.Provider).HasConversion<byte>();
        builder.Property(x => x.WindowsSid).HasMaxLength(200);
        builder.Property(x => x.PasswordHash).HasMaxLength(400);
        builder.Property(x => x.SecurityStamp).HasMaxLength(64).IsRequired();

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        builder.Property(x => x.FailedAttempts).HasDefaultValue(0, "DF_User_Failed");
        builder.Property(x => x.MustChangePassword).HasDefaultValue(false, "DF_User_MustChg");
        builder.Property(x => x.IsBootstrapAdmin).HasDefaultValue(false, "DF_User_Bootstrap");
        builder.Property(x => x.IsActive).HasDefaultValue(true, "DF_User_Active");

        builder.HasIndex(x => x.UserName).IsUnique().HasDatabaseName("UQ_User_Name");

        // SID унікальний лише серед доменних користувачів: у локальних він null,
        // а кілька null у фільтрованому індексі не конфліктують.
        builder.HasIndex(x => x.WindowsSid)
               .IsUnique()
               .HasFilter("[WindowsSid] IS NOT NULL")
               .HasDatabaseName("UX_User_Sid");

        // Bootstrap-адміністратор може бути лише один (D-97). Фільтр за
        // одиницею, а не унікальність по всьому стовпцю: нулів тут тисячі.
        builder.HasIndex(x => x.IsBootstrapAdmin)
               .IsUnique()
               .HasFilter("[IsBootstrapAdmin] = 1")
               .HasDatabaseName("UX_User_Bootstrap");

        // ⛔ Q-222: був у 02a-db-schema.md (FK_User_Policy), ніколи не
        // потрапив у цю конфігурацію.
        builder.HasOne<PasswordPolicy>()
               .WithMany()
               .HasForeignKey(x => x.PasswordPolicyId)
               .HasConstraintName("FK_User_Policy");
    }
}

/// <summary>Конфігурація <see cref="Role"/>.</summary>
public sealed class RoleConfiguration : IEntityTypeConfiguration<Role>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<Role> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("Role", "sec");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        builder.Property(x => x.IsBuiltIn).HasDefaultValue(false, "DF_Role_Built");
        builder.Property(x => x.IsActive).HasDefaultValue(true, "DF_Role_Act");
        builder.HasIndex(x => x.Code).IsUnique().HasDatabaseName("UQ_Role");
    }
}

/// <summary>Конфігурація <see cref="ResourceGrant"/>.</summary>
/// <remarks>
/// ⚠ <c>IsDeny</c> виграє на будь-якому рівні успадкування: заборона, яку
/// можна перекрити дозволом нижче, не є забороною (ФВ-6.7).
/// </remarks>
public sealed class ResourceGrantConfiguration : IEntityTypeConfiguration<ResourceGrant>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ResourceGrant> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("ResourceGrant", "sec");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.ResourceKind).HasConversion<byte>();
        builder.Property(x => x.Level).HasConversion<byte>();

        // DEFAULT-и з іменами за 02a-db-schema.md: безіменне обмеження
        // неможливо прибрати скриптом, не з'ясувавши спершу його
        // випадкове ім'я на конкретній базі.
        builder.Property(x => x.IsDeny).HasDefaultValue(false, "DF_Grant_Deny");

        builder.HasIndex(x => new { x.RoleId, x.ResourceKind, x.ResourceId })
               .IsUnique().HasDatabaseName("UQ_ResourceGrant");

        builder.HasOne<Role>().WithMany().HasForeignKey(x => x.RoleId)
               .HasConstraintName("FK_Grant_Role");
    }
}

/// <summary>Конфігурація <see cref="ApprovalState"/>.</summary>
/// <remarks>
/// ⚠ Це <b>єдине джерело істини</b> про робочий стан (<c>D-93</c>), і ключ у
/// нього — трійка «документ × аркуш × період»: подання відбувається на рівні
/// аркуша за період, а не документа цілком (<c>D-38</c>).
/// </remarks>
public sealed class ApprovalStateConfiguration : IEntityTypeConfiguration<ApprovalState>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ApprovalState> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("ApprovalState", "wf", t =>
        {
            t.HasCheckConstraint("CK_ApprState_Reopen", "ReopenedAt IS NULL OR ReopenReason IS NOT NULL");

            // R4: only an approved sheet holds content. An old build left running does not know these columns: reopening by it would
            // leave the content, and the next approval would carry the bindings of the one before. It gets an error instead.
            t.HasCheckConstraint(
                "CK_ApprState_Content", "Status = 2 OR (ApprovedBindingSetId IS NULL AND ApprovedRowMark IS NULL)");
        });

        // Ключ — сурогат; трійка «документ × аркуш × період» тримається
        // окремим UNIQUE (02a-db-schema.md).
        builder.HasKey(x => x.Id);
        // RS: + SheetCopyId; ⛔ HasFilter(null) — див. UQ_TableInstance (NULL = оригінал, рівно один).
        builder.HasIndex(x => new { x.DocumentId, x.SheetDefId, x.PeriodKey, x.SheetCopyId })
               .IsUnique().HasFilter(null).HasDatabaseName("UQ_ApprovalState");

        // The states of a whole document in one range, without a lookup per state: the list of documents (DocumentIssueCounts).
        builder.HasIndex(x => new { x.DocumentId, x.PeriodKey })
               .IncludeProperties(x => new { x.SheetDefId, x.SheetCopyId, x.Status, x.ReopenedAt })
               .HasDatabaseName("IX_ApprovalState_Document");

        // ⛔ No index may lead a question about one document to the approved sheets of all: an index by status did (a year of one document read
        // 358,791 pages). So the two below are filtered, and a question by document finds the document first in the one it can use.
        // I01: the few sheets that wait or were returned, among all approved ones ("My tasks").
        builder.HasIndex(x => new { x.DocumentId, x.PeriodKey, x.SheetDefId })
               .IncludeProperties(x => new { x.Status, x.SheetCopyId, x.SubmittedAt, x.SubmittedByUserId, x.CurrentStepId, x.ReopenedAt })
               .HasFilter("[Status] IN (0, 1, 3)")
               .HasDatabaseName("IX_ApprovalState_NotApproved");

        // I27: the approved sheets that keep no bindings, by sheet (BindingMonthStore). Only a question that names both conditions can use it; the
        // server matches IS NULL only when the column is in the index.
        builder.HasIndex(x => new { x.SheetDefId, x.DocumentId, x.PeriodKey })
               .IncludeProperties(x => new { x.SheetCopyId, x.ApprovedBindingSetId })
               .HasFilter("[Status] = 2 AND [ApprovedBindingSetId] IS NULL")
               .HasDatabaseName("IX_ApprovalState_WithoutBindings");

        builder.HasOne<Domain.Entities.Documents.DocumentSheet>()
               .WithMany()
               .HasForeignKey(x => x.SheetCopyId)
               .HasConstraintName("FK_ApprState_SheetCopy");

        builder.Property(x => x.Status).HasConversion<byte>();
        builder.Property(x => x.RejectedReason).HasMaxLength(1000);
        builder.Property(x => x.ReopenReason).HasMaxLength(1000);
        builder.Property(x => x.RowVersion).IsRowVersion();

        // ⛔ Q-222: були в 02a-db-schema.md (FK_ApprState_Doc/_Sheet), ніколи
        // не потрапили в цю конфігурацію.
        builder.HasOne<Domain.Entities.Documents.Document>()
               .WithMany()
               .HasForeignKey(x => x.DocumentId)
               .HasConstraintName("FK_ApprState_Doc");

        builder.HasOne<Domain.Entities.Configuration.SheetDef>()
               .WithMany()
               .HasForeignKey(x => x.SheetDefId)
               .HasConstraintName("FK_ApprState_Sheet");

        // R4: no cascade - a set in use cannot be deleted.
        builder.HasOne<Domain.Entities.Configuration.ApprovedBindingSet>()
               .WithMany()
               .HasForeignKey(x => x.ApprovedBindingSetId)
               .HasConstraintName("FK_ApprState_BindingSet");
    }
}

/// <summary>Configuration of <see cref="ApprovedHiddenRow"/>.</summary>
/// <remarks>No cascade: whoever deletes an approval and forgets its hidden rows fails loudly instead of leaving them hidden.</remarks>
public sealed class ApprovedHiddenRowConfiguration : IEntityTypeConfiguration<ApprovedHiddenRow>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ApprovedHiddenRow> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("ApprovedHiddenRow", "wf");
        builder.HasKey(x => new { x.ApprovalStateId, x.TableRowId });
        builder.HasOne<ApprovalState>()
               .WithMany()
               .HasForeignKey(x => x.ApprovalStateId)
               .HasConstraintName("FK_ApprHiddenRow_State");
    }
}

/// <summary>Configuration of <see cref="ApprovedLateColumn"/>.</summary>
/// <remarks>
/// No cascade, as with <see cref="ApprovedHiddenRow"/>: whoever deletes an approval and forgets its late columns fails loudly.
/// </remarks>
public sealed class ApprovedLateColumnConfiguration : IEntityTypeConfiguration<ApprovedLateColumn>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<ApprovedLateColumn> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("ApprovedLateColumn", "wf");
        builder.HasKey(x => new { x.ApprovalStateId, x.ColumnDefId });
        builder.HasOne<ApprovalState>()
               .WithMany()
               .HasForeignKey(x => x.ApprovalStateId)
               .HasConstraintName("FK_ApprLateColumn_State");
    }
}

/// <summary>Конфігурація <see cref="Permission"/>.</summary>
/// <remarks>
/// Ключ — сам код права, без сурогата: каталог фіксований і приходить із seed,
/// а посилаються на право саме за кодом.
/// </remarks>
public sealed class PermissionConfiguration : IEntityTypeConfiguration<Permission>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<Permission> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("Permission", "sec");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).HasColumnName("Code").HasMaxLength(64);
        builder.Property(x => x.Group).HasColumnName("Group").HasMaxLength(64).IsRequired();
        builder.LocalizedText(x => x.NameL10n);

        builder.Property(x => x.IsDangerous).HasDefaultValue(false, "DF_Perm_Dang");
    }
}

/// <summary>Конфігурація <see cref="PasswordPolicy"/>.</summary>
public sealed class PasswordPolicyConfiguration : IEntityTypeConfiguration<PasswordPolicy>
{
    /// <inheritdoc />
    public void Configure(EntityTypeBuilder<PasswordPolicy> builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ToTable("PasswordPolicy", "sec");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Code).HasMaxLength(64).IsRequired();
        builder.HasIndex(x => x.Code).IsUnique().HasDatabaseName("UQ_PasswordPolicy");

        builder.Property(x => x.MinLength).HasDefaultValue(12, "DF_PwdP_Len");
        builder.Property(x => x.RequireUpper).HasDefaultValue(true, "DF_PwdP_Up");
        builder.Property(x => x.RequireDigit).HasDefaultValue(true, "DF_PwdP_Dig");
        builder.Property(x => x.RequireSpecial).HasDefaultValue(false, "DF_PwdP_Spc");
        builder.Property(x => x.MaxFailedAttempts).HasDefaultValue(5, "DF_PwdP_Att");
        builder.Property(x => x.LockoutMinutes).HasDefaultValue(15, "DF_PwdP_Lck");
    }
}
