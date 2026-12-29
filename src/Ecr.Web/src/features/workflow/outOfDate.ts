import type { components } from '@/api/schema';
import { originLabel } from '@/features/audit/CellChangesTable';
import { periodNameOf, type PeriodName } from '@/features/documents/documentPeriod';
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

function line(nameOf: PeriodName, sheet: string, month: number | null, cause: string, at: string | null, by: string | null): string {
  const name = month === null ? sheet : t('workflow.outOfDate.sheet', { sheet, month: nameOf(month) });
  return `${name}: ${[causeText(cause), at === null ? '' : formatDateTime(at), by ?? ''].filter((part) => part !== '').join(', ')}`;
}

/** A change of a sheet the person sees only a part of comes without its time and its person: said so, not left out. */
function changeLine(
  nameOf: PeriodName,
  sheet: string,
  month: number | null,
  cause: string,
  at: string | null,
  by: string | null,
): string {
  const text = line(nameOf, month === null ? t('workflow.outOfDate.sheetOtherMonth', { sheet }) : sheet, month, cause, at, by);
  return at === null ? `${text} (${t('workflow.outOfDate.partly')})` : text;
}

/** One line per sheet: what changed, when and by whom; the changed reference data; then the sheets that were not calculated again. */
export function outOfDateLines(facts: OutOfDateFacts, nameOf: PeriodName = periodNameOf): readonly string[] {
  return [
    ...facts.changes.map((c) =>
      changeLine(nameOf, localized(c.sheetName) || c.sheetCode, c.periodKey ?? null, c.cause, c.changedAt ?? null, c.changedBy ?? null),
    ),
    ...facts.registries.map((r) => line(nameOf, localized(r.name) || r.code, null, 'registry', r.changedAt, null)),
    ...facts.behind.map((b) =>
      line(nameOf, localized(b.sheetName) || b.sheetCode, null, b.neverCalculated ? 'neverCalculated' : 'notCalculatedAgain', null, null),
    ),
  ];
}

/** The reason of an approval in the history: the text of a person as it is, the facts of an out-of-date sheet in words. */
export function approvalReasonText(reason: string | null | undefined, nameOf: PeriodName = periodNameOf): string {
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
      const change = !['registry', 'notCalculatedAgain', 'neverCalculated'].includes(e.w);
      return (change ? changeLine : line)(nameOf, sheet, e.m ?? null, e.w, e.at ?? null, e.by ?? null);
    }),
    ...(more > 0 ? [t('workflow.outOfDate.more', { count: String(more) })] : []),
    ...(record.h > 0 ? [t('workflow.outOfDate.hidden', { count: String(record.h) })] : []),
  ].join('\n');
}
