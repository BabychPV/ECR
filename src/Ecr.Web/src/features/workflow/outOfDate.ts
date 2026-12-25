import type { components } from '@/api/schema';
import { originLabel } from '@/features/audit/CellChangesTable';
import { formatPeriodKey } from '@/shared/format';
import { formatDateTime } from '@/shared/format/datetime';
import { t } from '@/shared/i18n';
import { localized } from '@/shared/i18n/localized';

/** Why the numbers of a submitted sheet are out of date, as the server tells the person who approves. */
export type OutOfDateFacts = components['schemas']['OutOfDateFacts'];

/** The word the reason of such an approval begins with; after it — the facts as JSON. */
const Word = 'outOfDate=';

/** What the history keeps: the names of the moment, whole entries only, the total always there. */
interface OutOfDateRecord {
  readonly k: string;
  readonly c?: string | null;
  /** How many entries there were; more than `s` holds when they did not fit. */
  readonly n: number;
  /** Sheets the reader may not see. */
  readonly h: number;
  readonly s: readonly {
    readonly s: string;
    readonly t?: Readonly<Record<string, string>> | null;
    readonly m?: number | null;
    readonly at?: string | null;
    readonly by?: string | null;
    readonly w: string;
  }[];
}

/** The cause in words: literal keys, so that the catalog guard sees them. */
function causeText(cause: string): string {
  switch (cause) {
    case 'notCalculatedAgain':
      return t('workflow.outOfDate.cause.notCalculatedAgain');
    case 'neverCalculated':
      return t('workflow.outOfDate.cause.neverCalculated');
    case 'Integration':
      return t('workflow.outOfDate.cause.source');
    case 'Permit':
      return t('workflow.outOfDate.cause.permit');
    case 'RegistryChanged':
    case 'registry':
      return t('workflow.outOfDate.cause.registry');
    default: {
      const label = originLabel(cause);
      return label === cause ? t('workflow.outOfDate.cause.other') : label;
    }
  }
}

function line(sheet: string, month: number | null, cause: string, at: string | null, by: string | null): string {
  const name = month === null ? sheet : t('workflow.outOfDate.sheet', { sheet, month: formatPeriodKey(month) });
  return `${name}: ${[causeText(cause), at === null ? '' : formatDateTime(at), by ?? ''].filter((part) => part !== '').join(', ')}`;
}

/** One line per sheet: what changed, when and by whom; the changed reference data; then the sheets that were not calculated again. */
export function outOfDateLines(facts: OutOfDateFacts): readonly string[] {
  return [
    ...facts.changes.map((c) => {
      const sheet = localized(c.sheetName) || c.sheetCode;
      return c.periodKey == null
        ? line(t('workflow.outOfDate.sheetOtherMonth', { sheet }), null, c.cause, c.changedAt, c.changedBy ?? null)
        : line(sheet, c.periodKey, c.cause, c.changedAt, c.changedBy ?? null);
    }),
    ...facts.registries.map((r) => line(localized(r.name) || r.code, null, 'registry', r.changedAt, null)),
    ...facts.behind.map((b) =>
      line(localized(b.sheetName) || b.sheetCode, null, b.neverCalculated ? 'neverCalculated' : 'notCalculatedAgain', null, null),
    ),
  ];
}

/** The reason of an approval in the history: the text of a person as it is, the facts of an out-of-date sheet in words. */
export function approvalReasonText(reason: string | null | undefined): string {
  if (reason == null || !reason.startsWith(Word)) return reason ?? '';
  let record: OutOfDateRecord;
  try {
    record = JSON.parse(reason.slice(Word.length)) as OutOfDateRecord;
  } catch {
    return reason;
  }

  // A comment of a person that only begins like the facts.
  if (typeof record.k !== 'string' || !Array.isArray(record.s)) return reason;

  const head =
    record.k === 'neverCalculated'
      ? t('workflow.outOfDate.historyNeverCalculated')
      : record.c == null
        ? t('workflow.outOfDate.historySources')
        : t('workflow.outOfDate.history', { date: formatDateTime(record.c) });
  const more = record.n - record.s.length;
  return [
    head,
    ...record.s.map((e) => {
      const sheet = localized(e.t == null ? null : { values: { ...e.t } }) || e.s;
      const change = e.at != null && e.w !== 'registry';
      return line(
        change && e.m == null ? t('workflow.outOfDate.sheetOtherMonth', { sheet }) : sheet, e.m ?? null, e.w, e.at ?? null, e.by ?? null,
      );
    }),
    ...(more > 0 ? [t('workflow.outOfDate.more', { count: String(more) })] : []),
    ...(record.h > 0 ? [t('workflow.outOfDate.hidden', { count: String(record.h) })] : []),
  ].join('\n');
}
