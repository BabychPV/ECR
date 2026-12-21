import type { DatasetSpec } from './draftModel';

/** The schema of report dataset views: `rpt_reader` has `SELECT` on it. */
const ViewSchema = 'rpt';

/**
 * Service columns the query template starts with: a report filters by them (project, period, state, archive) and
 * tells branches apart. The full list of view service columns is longer — the template takes those a report almost always needs.
 */
const StubServiceColumns = ['_ProjectCode', '_PeriodKey', '_Status', '_SourceOrdinal'] as const;

function quoted(name: string): string {
  return `[${name.replaceAll(']', ']]')}]`;
}

/** Full view name of a dataset as a report writes it: `rpt.ds_WaterIntake`. */
export function contractViewName(viewName: string): string {
  return `${ViewSchema}.${viewName}`;
}

/** Contract columns as text — «code, tab, type» in rows: pastes into a table or letter without edits. */
export function contractColumnsText(spec: DatasetSpec): string {
  return spec.columns.map((column) => `${column.code}\t${column.kind}`).join('\n');
}

/**
 * A query template for a report: service columns, dataset columns in contract order and typical filters.
 *
 * ⚠ Filters are exactly by service columns without wrappers: only such conditions reach the tables through the `UNION ALL`
 * of branches (17-rpt-datasets.sql). `_PeriodKey` = year × 100 + month.
 */
export function contractSelectText(viewName: string, spec: DatasetSpec): string {
  const columns = [...StubServiceColumns, ...spec.columns.map((column) => column.code)].map(quoted);
  return [
    'SELECT',
    columns.map((column) => `    ${column}`).join(',\n'),
    `FROM ${ViewSchema}.${quoted(viewName)}`,
    'WHERE [_ProjectCode] = @ProjectCode',
    '  AND [_PeriodKey] BETWEEN @PeriodFrom AND @PeriodTo -- yyyymm, e.g. 202601',
    '  AND [_IsArchived] = 0;',
  ].join('\n');
}
