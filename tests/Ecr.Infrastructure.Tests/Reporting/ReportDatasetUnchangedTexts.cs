namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>Texts of <see cref="ReportDatasetUnchangedTextTests"/>, as the procedure of 17dc72989 builds them.</summary>
internal static class ReportDatasetUnchangedTexts
{
    public const string Tables =
        """
        SELECT s.[_ProjectId], s.[_ProjectCode], s.[_DocumentId], s.[_DocumentKey], s.[_PeriodKey], CAST(NULL AS tinyint) AS [_Month], s.[_Status], s.[_RowId], s.[_RowKey], s.[_RowOrdinal], s.[_TemplateVersion], s.[_SheetCopyOrdinal], s.[_SheetDisplayName], s.[_IsArchived], s.[_WorkflowMode], s.[_RecalculatedAfterSubmission],
               CAST(1 AS int) AS [_SourceOrdinal], CAST(N'T' AS nvarchar(100)) AS [_SourceTemplate], CAST(N'Old' AS nvarchar(100)) AS [_SourceTable],
               CAST(N'row' AS nvarchar(10)) AS [_PermitSource],
               s.[Vol] AS [Volume], COALESCE(TRY_CAST(s.[Blank] AS nvarchar(4000)), TRY_CAST(s.[Vol] AS nvarchar(4000)), TRY_CAST(s.[Note] AS nvarchar(4000)), NULL) AS [Note], TRY_CAST(j1.[Permit_Number] AS nvarchar(4000)) AS [Permit], TRY_CAST(COALESCE((SELECT TOP (1) MONTH(mp.PeriodStart) FROM doc.Period AS mp WHERE mp.ProjectId = s.[_ProjectId] AND mp.PeriodKey = s.[_PeriodKey]), s.[_PeriodKey] % 100) AS decimal(34, 16)) AS [Mon]
          FROM rpt.[v_T_S_Old] AS s
          LEFT JOIN rpt.[pt_AIR] AS j1 ON j1.[_EntryId] = s.[Unit_Id]
         WHERE s.[_PeriodKey] <= 202606 AND s.[_TemplateVersion] IN (N'1', N'7') AND s.[Note] IS NOT NULL AND s.[Unit_Id] IN (N'5', N'6')
        UNION ALL
        SELECT s.[_ProjectId], s.[_ProjectCode], s.[_DocumentId], s.[_DocumentKey], s.[_PeriodKey], s.[_Month], s.[_Status], s.[_RowId], s.[_RowKey], s.[_RowOrdinal], s.[_TemplateVersion], s.[_SheetCopyOrdinal], s.[_SheetDisplayName], s.[_IsArchived], s.[_WorkflowMode], s.[_RecalculatedAfterSubmission],
               CAST(2 AS int) AS [_SourceOrdinal], CAST(N'T' AS nvarchar(100)) AS [_SourceTemplate], CAST(N'New' AS nvarchar(100)) AS [_SourceTable],
               CAST(NULL AS nvarchar(10)) AS [_PermitSource],
               TRY_CAST(s.[Volume] AS decimal(34, 16)) AS [Volume], TRY_CAST(N'o''ne' AS nvarchar(4000)) AS [Note], CAST(NULL AS nvarchar(4000)) AS [Permit], TRY_CAST(CASE WHEN s.[_Month] BETWEEN 1 AND 12 THEN s.[_Month] ELSE 0 END AS decimal(34, 16)) AS [Mon]
          FROM rpt.[v_T_S_New_m] AS s
         WHERE s.[_PeriodKey] >= 202601 AND CASE WHEN s.[_Month] BETWEEN 1 AND 12 THEN s.[_PeriodKey] / 100 * 100 + s.[_Month] ELSE s.[_PeriodKey] END BETWEEN 202607 AND 999912
        """;

    public const string Fact =
        """
        SELECT s.[_ProjectId], s.[_ProjectCode], s.[_DocumentId], s.[_DocumentKey], s.[_PeriodKey], s.[_Month], s.[_Status], s.[_RowId], s.[_RowKey], s.[_RowOrdinal], s.[_TemplateVersion], s.[_SheetCopyOrdinal], s.[_SheetDisplayName], s.[_IsArchived], s.[_WorkflowMode], s.[_RecalculatedAfterSubmission],
               CAST(1 AS int) AS [_SourceOrdinal], CAST(N'T' AS nvarchar(100)) AS [_SourceTemplate], CAST(N'Fact' AS nvarchar(100)) AS [_SourceTable],
               CAST(N'row' AS nvarchar(10)) AS [_PermitSource],
               s.[Value] AS [Volume], TRY_CAST(s.[PermitCode] AS nvarchar(4000)) AS [Note], TRY_CAST(j1.[Permit_Number] AS nvarchar(4000)) AS [Permit], TRY_CAST(CASE WHEN s.[_Month] BETWEEN 1 AND 12 THEN s.[_Month] ELSE 0 END AS decimal(34, 16)) AS [Mon]
          FROM rpt.[v_T_S_Fact_p] AS s
          LEFT JOIN rpt.[pt_AIR] AS j1 ON j1.[_EntryId] = s.[Permit_Id]
         WHERE s.[_PeriodKey] >= 202601 AND s.[_PeriodKey] <= 202612 AND CASE WHEN s.[_Month] BETWEEN 1 AND 12 THEN s.[_PeriodKey] / 100 * 100 + s.[_Month] ELSE s.[_PeriodKey] END BETWEEN 202601 AND 202612
        """;

    public const string Stream =
        """
        SELECT TRY_CAST(s.[ProjectId] AS int) AS [_ProjectId], TRY_CAST(s.[ProjectCode] AS nvarchar(64)) AS [_ProjectCode], CAST(NULL AS bigint) AS [_DocumentId], CAST(NULL AS nvarchar(200)) AS [_DocumentKey], CAST(s.[_PeriodKey] AS int) AS [_PeriodKey], CAST(NULL AS tinyint) AS [_Month], CAST(CASE CAST(s.[_PeriodStatus] AS nvarchar(40)) WHEN N'Approved' THEN 2 WHEN N'Open' THEN 0 END AS tinyint) AS [_Status], CAST(NULL AS bigint) AS [_RowId], CAST(NULL AS nvarchar(100)) AS [_RowKey], CAST(NULL AS int) AS [_RowOrdinal], CAST(NULL AS nvarchar(20)) AS [_TemplateVersion], CAST(NULL AS smallint) AS [_SheetCopyOrdinal], CAST(NULL AS nvarchar(4000)) AS [_SheetDisplayName], CAST(NULL AS bit) AS [_IsArchived], CAST(NULL AS tinyint) AS [_WorkflowMode], CAST(NULL AS tinyint) AS [_RecalculatedAfterSubmission],
               CAST(1 AS int) AS [_SourceOrdinal], CAST(N'' AS nvarchar(100)) AS [_SourceTemplate], CAST(N'FLARE' AS nvarchar(100)) AS [_SourceTable],
               CAST(N'row' AS nvarchar(10)) AS [_PermitSource],
               TRY_CAST(s.[CO2] AS decimal(34, 16)) AS [Volume], s.[Source] AS [Note], TRY_CAST(j1.[Permit_Number] AS nvarchar(4000)) AS [Permit], TRY_CAST(s.[_PeriodKey] AS decimal(34, 16)) AS [Mon],
               TRY_CAST(s.[_OutdatedReason] AS nvarchar(32)) AS [_OutdatedReason]
          FROM rpt.[cs_FLARE] AS s
          LEFT JOIN rpt.[pt_AIR] AS j1 ON j1.[_EntryId] = s.[_PermitId]
         WHERE s.[_PeriodKey] >= 202601 AND s.[Source] IN (N'F1')
        UNION ALL
        SELECT s.[_ProjectId], s.[_ProjectCode], s.[_DocumentId], s.[_DocumentKey], s.[_PeriodKey], CAST(NULL AS tinyint) AS [_Month], s.[_Status], s.[_RowId], s.[_RowKey], s.[_RowOrdinal], s.[_TemplateVersion], s.[_SheetCopyOrdinal], s.[_SheetDisplayName], s.[_IsArchived], s.[_WorkflowMode], s.[_RecalculatedAfterSubmission],
               CAST(2 AS int) AS [_SourceOrdinal], CAST(N'T' AS nvarchar(100)) AS [_SourceTemplate], CAST(N'Old' AS nvarchar(100)) AS [_SourceTable],
               CAST(NULL AS nvarchar(10)) AS [_PermitSource],
               s.[Vol] AS [Volume], CAST(NULL AS nvarchar(4000)) AS [Note], CAST(NULL AS nvarchar(4000)) AS [Permit], CAST(NULL AS decimal(34, 16)) AS [Mon],
               CAST(NULL AS nvarchar(32)) AS [_OutdatedReason]
          FROM rpt.[v_T_S_Old] AS s
        """;
}
