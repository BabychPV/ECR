namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Data step of the migration <c>PE01PermitActualEnd</c> (F432): a record whose actual end (the field with the role <c>permit.actualEnd</c>) is earlier
/// than its term ends on that day, as the application writes it from now on. The rows of its keys end with it.
/// </summary>
/// <remarks>
/// A second run changes nothing. An actual end that isn't after the start would leave no valid day: such a record is left as it is and named in the
/// log. The registry counts as changed, so what was calculated from it is shown as behind; no stored number changes by itself. The old term stays in
/// the history of the record, so there is no way back of the data: <c>Down</c> does nothing.
/// </remarks>
public static class PermitActualEndMigrationSql
{
    /// <summary>Ends the records of one registry on their actual end; <c>@registry</c> is <c>NULL</c> - of all of them. Leaves <c>@ended</c>.</summary>
    internal const string EndRecords = """
        DECLARE @ended TABLE (Id bigint NOT NULL PRIMARY KEY, RegistryDefId int NOT NULL, ValidTo date NOT NULL);
        UPDATE e SET e.ValidTo = CAST(v.ValueDate AS date)
        OUTPUT inserted.Id, inserted.RegistryDefId, inserted.ValidTo INTO @ended (Id, RegistryDefId, ValidTo)
          FROM dic.RegistryEntry AS e
          JOIN cfg.RegistryFieldDef AS f ON f.RegistryDefId = e.RegistryDefId AND f.SystemRole = N'permit.actualEnd'
          JOIN dic.RegistryValue AS v ON v.RegistryEntryId = e.Id AND v.RegistryFieldDefId = f.Id
         WHERE v.ValueDate IS NOT NULL AND (@registry IS NULL OR e.RegistryDefId = @registry)
           AND (e.ValidTo IS NULL OR CAST(v.ValueDate AS date) < e.ValidTo)
           AND (e.ValidFrom IS NULL OR CAST(v.ValueDate AS date) > e.ValidFrom);

        UPDATE k SET k.ValidTo = n.ValidTo FROM dic.RegistryEntryKey AS k JOIN @ended AS n ON n.Id = k.RegistryEntryId;
        """;

    /// <summary>The whole step of the migration.</summary>
    public const string EndOnActualEnd = "DECLARE @registry int = NULL;\n" + EndRecords + """


        UPDATE d SET d.DataRevision = d.DataRevision + 1, d.DataChangedAt = SYSUTCDATETIME()
          FROM cfg.RegistryDef AS d WHERE d.Id IN (SELECT n.RegistryDefId FROM @ended AS n);

        DECLARE @left nvarchar(max) = STUFF((
            SELECT CONCAT(N', ', e.Id)
              FROM dic.RegistryEntry AS e
              JOIN cfg.RegistryFieldDef AS f ON f.RegistryDefId = e.RegistryDefId AND f.SystemRole = N'permit.actualEnd'
              JOIN dic.RegistryValue AS v ON v.RegistryEntryId = e.Id AND v.RegistryFieldDefId = f.Id
             WHERE CAST(v.ValueDate AS date) <= e.ValidFrom
             ORDER BY e.Id
               FOR XML PATH('')), 1, 2, N'');
        IF @left IS NOT NULL PRINT CONCAT(N'PE01: the actual end is not after the start, the term is left as it is. Records: ', @left);
        """;
}
