import type { DatasetSpec } from './draftModel';

/** Схема вʼюх звітних наборів: `rpt_reader` має на неї `SELECT`. */
const ViewSchema = 'rpt';

/**
 * Службові колонки, з яких починається заготовка запиту: за ними звіт фільтрує (проєкт, період, стан, архів) і
 * розрізняє гілки. Повний перелік службових колонок вʼюхи довший — заготовка бере потрібні звіту майже завжди.
 */
const StubServiceColumns = ['_ProjectCode', '_PeriodKey', '_Status', '_SourceOrdinal'] as const;

function quoted(name: string): string {
  return `[${name.replaceAll(']', ']]')}]`;
}

/** Повне імʼя вʼюхи набору, як його пише звіт: `rpt.ds_WaterIntake`. */
export function contractViewName(viewName: string): string {
  return `${ViewSchema}.${viewName}`;
}

/** Колонки контракту текстом — «код, таб, тип» рядками: вставляється в таблицю чи лист без правок. */
export function contractColumnsText(spec: DatasetSpec): string {
  return spec.columns.map((column) => `${column.code}\t${column.kind}`).join('\n');
}

/**
 * Заготовка запиту для звіту: службові колонки, колонки набору в порядку контракту й типові фільтри.
 *
 * ⚠ Фільтри — саме за службовими колонками без обгорток: лише такі умови доходять до таблиць крізь `UNION ALL`
 * гілок (17-rpt-datasets.sql). `_PeriodKey` = рік × 100 + місяць.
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
