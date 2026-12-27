import { t } from '@/shared/i18n';

/**
 * ✎ D-461: the cell change reason (`aud.CellChange.Reason`) in the interface language; `null` — no reason.
 *
 * ⚠ The reason is entered by a person when they set a manual value instead of a formula (`Origin = FormulaOverride`) — it is
 * shown as is. Without a person the server writes these literals: «Excel import» (`PatchCellsHandler.ExcelImportOverrideReason`
 * — the workbook import replaced a formula), «Version migration» (`FormulaOverrideMigration.Reason` — the version transfer returned
 * the formula); ✎ audit 31.10 (F2) — «Version migration: no formula» (`FormulaOverrideMigration.UnformulatedReason` — in
 * the target version no formula calculates the cell, the value stayed as entered). Only they are translated, by exact match: a similar human text is their words, not a system literal.
 * Keys — as LITERALS, so that the guard `EndpointCoverageTests` checks each against `09-seed.sql`.
 */
export function cellChangeReasonText(reason: string | null | undefined): string | null {
  if (reason === null || reason === undefined || reason.trim().length === 0) return null;

  switch (reason) {
    case 'Excel import':
      return t('audit.reasonExcelImport');
    case 'Version migration':
      return t('audit.reasonVersionMigration');
    case 'Version migration: no formula':
      return t('audit.reasonVersionMigrationNoFormula');
    // Point 61: a move or a calculation emptied a calculated cell (`ColumnsWithoutFormula.Reason`).
    case 'No formula':
      return t('audit.reasonNoFormula');
    // F13: the reason of a calculated total (`LateRows.LeftOutReason`).
    case 'Rows added after approval left out':
      return t('audit.reasonLateRowsLeftOut');
    default:
      return reason;
  }
}
