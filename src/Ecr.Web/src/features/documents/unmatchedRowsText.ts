import { language, t } from '@/shared/i18n';
import { groupRowCount, type UnmatchedRowRef, type UnmatchedTableGroup } from './unmatchedRowsModel';

/*
 * Words for the rows the calculation did not take. In one place, so that Issues and the panel of the results say the same about the
 * same row; without components, so that the panel does not pull the banner and its step window along.
 */

/**
 * Count in words in the interface language: keys `<key>.one|few|other` (`Intl.PluralRules`; `many` is read as `other`).
 * ⚠ The internal code `kz` is `kk` for Intl (Kazakh distinguishes only one/other; in the kz catalog the forms are identical).
 */
export function plural(key: 'document.unmatchedRows.rows' | 'document.unmatchedRows.tables', count: number): string {
  let category: string;
  try {
    category = new Intl.PluralRules(language() === 'kz' ? 'kk' : language()).select(count);
  } catch {
    category = count === 1 ? 'one' : 'other';
  }
  const params = { count: String(count) };

  // ⛔ Keys as literals: the `EndpointCoverageTests` guard does not accept a catalog key built from variables.
  if (key === 'document.unmatchedRows.rows') {
    if (category === 'one') return t('document.unmatchedRows.rows.one', params);
    if (category === 'few') return t('document.unmatchedRows.rows.few', params);

    return t('document.unmatchedRows.rows.other', params);
  }
  if (category === 'one') return t('document.unmatchedRows.tables.one', params);
  if (category === 'few') return t('document.unmatchedRows.tables.few', params);

  return t('document.unmatchedRows.tables.other', params);
}

/** «Sheet · Table»; without a sheet (the table is not among the document's tables) — the table alone. */
export function tableTitle(group: UnmatchedTableGroup): string {
  return group.sheetName.length > 0 ? `${group.sheetName} · ${group.tableName}` : group.tableName;
}

/**
 * Group title by kind: a kept or missing result of the year, inactive (B66), step error (B66), without inputs, rejected, without
 * a rule.
 */
export function groupTitle(group: UnmatchedTableGroup): string {
  const table = tableTitle(group);
  if (group.held.length > 0) {
    const columns = group.held.map((column) => column.name).join(', ');

    return `${table} · ${t(group.missingYear ? 'inspector.issues.calc.yearMissing.problem' : 'inspector.issues.calc.yearHeld.problem', { columns })}`;
  }

  const rows = plural('document.unmatchedRows.rows', groupRowCount(group));
  if (group.inactive) return t('document.inactiveRows.group', { table, rows });
  if (group.stepError) return t('document.stepErrorRows.group', { table, rows });
  if (group.missingInputs) return t('document.missingInputRows.group', { table, rows });
  if (group.inputsByMonth) return t('document.inputsByMonthRows.group', { table, rows });
  if (group.rejected) return t('document.rejectedRows.group', { table, rows });

  return t('document.unmatchedRows.group', { table, rows });
}

/** Why the rows of the group have no number and what to do; `null` — the title says it, the rest is in Issues (a result of the year). */
export function groupHint(group: UnmatchedTableGroup): string | null {
  if (group.held.length > 0) return null;
  if (group.inactive) return t('document.inactiveRows.hint');
  if (group.stepError) return t('document.stepErrorRows.hint');
  if (group.missingInputs) return t('document.missingInputRows.hint');
  if (group.inputsByMonth) return t('document.inputsByMonthRows.hint');
  if (group.rejected) return t('document.rejectedRows.hint');

  return t('document.unmatchedRows.hint');
}

/**
 * Row label: number and (with a hint) the current value in the rule columns — «Row 2: «Sample A-0»».
 * ✎ 10.11: rejected by the category rule — the rule and the columns to fill: «Row 1 · rule R_C05_01_01: fill …».
 */
export function rowLabel(row: UnmatchedRowRef, rejected: boolean): string {
  // B66: step error — «Row 4 · step «Total»: #VALUE» (+ how many more row steps failed).
  if (row.stepError !== null) {
    const params = { row: String(row.rowNumber), step: row.stepError.step, error: row.stepError.error };
    return row.stepError.failedSteps > 1
      ? t('document.stepErrorRows.rowMore', { ...params, more: String(row.stepError.failedSteps - 1) })
      : t('document.stepErrorRows.row', params);
  }
  if (rejected) {
    const rule = row.ruleCode ?? t('document.rejectedRows.ruleUnknown');
    if (row.missingColumns.length === 0) return t('document.rejectedRows.row', { row: String(row.rowNumber), rule });

    return t('document.rejectedRows.rowFill', {
      row: String(row.rowNumber),
      rule,
      // AN-164b: an input outside the table columns is already labelled by the catalog («input data «code»») — without the second quotes.
      columns: row.missingColumns.map((column) => (column.column ? `«${column.name}»` : column.name)).join(', '),
    });
  }
  if (row.currentValues === null) return t('document.unmatchedRows.row', { row: String(row.rowNumber) });

  const value = row.currentValues.map((v) => (v === '' ? t('document.unmatchedRows.emptyValue') : v)).join(' / ');

  return t('document.unmatchedRows.rowValue', { row: String(row.rowNumber), value });
}
