// src/Ecr.Infrastructure/Persistence/Migrations/FR01FieldRolesData.cs
namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Data steps of the migration <c>FR01FieldRoles</c>. ⛔ The only place that reads the MEANING of a field from its code: nothing in
/// an existing database says which field is the number, so the codes of today are used once. After it only roles count.
/// </summary>
/// <remarks>
/// Dynamic SQL: the idempotent script compiles a batch also when the column does not exist yet. A second run changes nothing: a
/// field with a role and a role that is taken are left alone.
/// </remarks>
public static class FieldRolesMigrationSql
{
    /// <summary>Roles of the header fields of every permit type; the data type has to fit the role.</summary>
    public const string FillPermitRoles = """
        EXEC(N'UPDATE f
                  SET f.SystemRole = v.Role
                 FROM cfg.RegistryFieldDef AS f
                 JOIN (VALUES (N''Permit_Number'', N''permit.number'', 0), (N''Location'', N''permit.location'', 0),
                              (N''Issue_Date'', N''permit.issueDate'', 4), (N''Actual_End_Date'', N''permit.actualEnd'', 4),
                              (N''Form_300'', N''report.form300'', 3), (N''Form_301'', N''report.form301'', 3),
                              (N''Form_302'', N''report.form302'', 3), (N''TOx'', N''report.tox'', 3)) AS v (Code, Role, DataType)
                   ON v.Code = f.Code AND v.DataType = f.DataType
                WHERE f.SystemRole IS NULL
                  AND EXISTS (SELECT 1 FROM cfg.PermitTypeDef AS t WHERE t.HeaderRegistryDefId = f.RegistryDefId)
                  AND NOT EXISTS (SELECT 1 FROM cfg.RegistryFieldDef AS o
                                   WHERE o.RegistryDefId = f.RegistryDefId AND o.SystemRole = v.Role);');
        """;

    /// <summary>
    /// Roles of the emission tables of the air permit type and of their columns. Only the type the system itself created: a leftover
    /// type with tables of the same codes would add rows to the report views.
    /// </summary>
    public const string FillAirRoles = """
        EXEC(N'UPDATE t
                  SET t.SystemRole = v.Role
                 FROM cfg.PermitTypeTable AS t
                 JOIN cfg.PermitTypeDef AS p ON p.Id = t.PermitTypeDefId AND p.Code = N''AIR''
                 JOIN (VALUES (N''AIR_SOURCES'', N''air.sources''), (N''AIR_SOURCE_SUBSTANCES'', N''air.sourceSubstances'')) AS v (Code, Role)
                   ON v.Code = t.Code
                WHERE t.SystemRole IS NULL
                  AND NOT EXISTS (SELECT 1 FROM cfg.PermitTypeTable AS o WHERE o.PermitTypeDefId = t.PermitTypeDefId AND o.SystemRole = v.Role);
               UPDATE f
                  SET f.SystemRole = v.Role
                 FROM cfg.RegistryFieldDef AS f
                 JOIN cfg.PermitTypeTable AS t ON t.RegistryDefId = f.RegistryDefId
                 JOIN (VALUES (N''air.sources'', N''NAE'', N''air.nae''), (N''air.sources'', N''REGION'', N''air.region''),
                              (N''air.sources'', N''AREA'', N''air.area''), (N''air.sources'', N''SITE_LABEL'', N''air.siteLabel''),
                              (N''air.sources'', N''PRODUCTION_CODE'', N''air.productionCode''), (N''air.sources'', N''SOURCE_NAME'', N''air.sourceName''),
                              (N''air.sources'', N''QUANTITY'', N''air.quantity''), (N''air.sources'', N''HOURS_PER_YEAR'', N''air.hoursPerYear''),
                              (N''air.sources'', N''POINT_NAME'', N''air.pointName''), (N''air.sources'', N''SOURCE_TYPE'', N''air.sourceType''),
                              (N''air.sources'', N''HEIGHT'', N''air.height''), (N''air.sources'', N''DIAMETER'', N''air.diameter''),
                              (N''air.sources'', N''VELOCITY'', N''air.velocity''), (N''air.sources'', N''VOLUME'', N''air.volume''),
                              (N''air.sources'', N''TEMPERATURE'', N''air.temperature''), (N''air.sources'', N''X1'', N''air.x1''),
                              (N''air.sources'', N''Y1'', N''air.y1''), (N''air.sources'', N''X2'', N''air.x2''),
                              (N''air.sources'', N''Y2'', N''air.y2''), (N''air.sourceSubstances'', N''SOURCE'', N''air.source''),
                              (N''air.sourceSubstances'', N''SUBSTANCE'', N''air.substance''), (N''air.sourceSubstances'', N''GRAMS_PER_SECOND'', N''air.gramsPerSecond''),
                              (N''air.sourceSubstances'', N''MG_PER_NM3'', N''air.mgPerNm3''), (N''air.sourceSubstances'', N''TONS_PER_YEAR'', N''air.tonsPerYear'')) AS v (TableRole, Code, Role)
                   ON v.TableRole = t.SystemRole AND v.Code = f.Code
                WHERE f.SystemRole IS NULL
                  AND NOT EXISTS (SELECT 1 FROM cfg.RegistryFieldDef AS o WHERE o.RegistryDefId = f.RegistryDefId AND o.SystemRole = v.Role);');
        """;

    /// <summary>
    /// Roles of registry fields and of the document header. Every registry with the known code gets the role, because until now
    /// every registry with that code was read: results stay the same.
    /// </summary>
    public const string FillRegistryAndHeaderRoles = """
        EXEC(N'UPDATE f
                  SET f.SystemRole = N''substance.code''
                 FROM cfg.RegistryFieldDef AS f
                WHERE f.Code = N''SUBSTANCE_CODE'' AND f.DataType IN (0, 1, 2) AND f.SystemRole IS NULL
                  AND NOT EXISTS (SELECT 1 FROM cfg.RegistryFieldDef AS o
                                   WHERE o.RegistryDefId = f.RegistryDefId AND o.SystemRole = N''substance.code'');
               UPDATE f
                  SET f.SystemRole = N''nae.code''
                 FROM cfg.RegistryFieldDef AS f
                WHERE f.Code = N''NaeCode'' AND f.DataType = 0 AND f.SystemRole IS NULL
                  AND NOT EXISTS (SELECT 1 FROM cfg.RegistryFieldDef AS o
                                   WHERE o.RegistryDefId = f.RegistryDefId AND o.SystemRole = N''nae.code'');
               UPDATE h
                  SET h.SystemRole = N''document.facility''
                 FROM cfg.HeaderFieldDef AS h
                WHERE h.Code = N''Facility'' AND h.DataType IN (0, 5) AND h.IsDeleted = 0 AND h.SystemRole IS NULL
                  AND NOT EXISTS (SELECT 1 FROM cfg.HeaderFieldDef AS o
                                   WHERE o.TemplateVersionId = h.TemplateVersionId AND o.SystemRole = N''document.facility''
                                     AND o.IsDeleted = 0);');
        """;

    /// <summary>Upgrade log: published types without a role the application needs. Never an error: the upgrade goes on.</summary>
    public const string ReportMissingPermitRoles = """
        EXEC(N'DECLARE @missing nvarchar(max) = STUFF((
                  SELECT N''; '' + t.Code + N'': '' + v.Role
                    FROM cfg.PermitTypeDef AS t
                   CROSS JOIN (VALUES (N''permit.number''), (N''permit.location''), (N''permit.issueDate''), (N''permit.actualEnd'')) AS v (Role)
                   WHERE t.Status = 1
                     AND NOT EXISTS (SELECT 1 FROM cfg.RegistryFieldDef AS f
                                      WHERE f.RegistryDefId = t.HeaderRegistryDefId AND f.SystemRole = v.Role)
                   ORDER BY t.Code, v.Role
                     FOR XML PATH(N''''), TYPE).value(N''.'', N''nvarchar(max)''), 1, 2, N'''');
               IF @missing IS NOT NULL
                   PRINT N''FR01: permit types without a field role (publish the type again to set it): '' + LEFT(@missing, 3500);');
        """;
}
