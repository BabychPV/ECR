import type { DatasetSpec } from './draftModel';

/** The schema of report dataset views: `rpt_reader` has `SELECT` on it. */
const ViewSchema = 'rpt';

/**
 * Service columns the query template starts with: a report filters by them (project, period, state, archive) and
 * tells branches apart. The full list of view service columns is longer — the template takes those a report almost always needs.
 */
const StubServiceColumns = ['_ProjectCode', '_PeriodKey', '_Status', '_SourceOrdinal'] as const;

/** Whether a source starts from a permit: the view then has the column `_PermitStatus`. */
export function hasPermitSource(spec: DatasetSpec): boolean {
  return spec.sources.some((source) => source.shape === 'Permit');
}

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
  const permits = hasPermitSource(spec);
  const onlyPermits = permits && spec.sources.every((source) => source.shape === 'Permit');
  const service = [...(onlyPermits ? [] : StubServiceColumns), ...(permits ? ['_PermitStatus'] : [])];
  const columns = [...service, ...spec.columns.map((column) => column.code)].map(quoted);
  // A permit has no project and no month: the usual filters would leave none of its rows.
  if (onlyPermits) {
    return [
      'SELECT',
      columns.map((column) => `    ${column}`).join(',\n'),
      `FROM ${ViewSchema}.${quoted(viewName)}`,
      "WHERE [_PermitStatus] = N'Active'; -- Draft, NotStarted, Active, Expired",
    ].join('\n');
  }
  return [
    'SELECT',
    columns.map((column) => `    ${column}`).join(',\n'),
    `FROM ${ViewSchema}.${quoted(viewName)}`,
    ...(permits ? ['-- Permits have no project and no month: read them separately, WHERE [_PermitStatus] IS NOT NULL.'] : []),
    'WHERE [_ProjectCode] = @ProjectCode',
    '  AND [_PeriodKey] BETWEEN @PeriodFrom AND @PeriodTo -- yyyymm, e.g. 202601',
    '  AND [_IsArchived] = 0;',
  ].join('\n');
}
