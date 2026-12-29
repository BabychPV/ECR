import { EcrApiError } from '@/api/client';
import { periodNameOf, type PeriodName } from './documentPeriod';

/** The «whose data will disappear» row for the delete dialog. */
export interface LostDataRow {
  readonly name: string;
  /** Sheet · table · period (a sheet the person does not see is not named by the server). */
  readonly place: string;
  readonly edits: number;
}

/**
 * ✎ P-1129-ACCESS (R1): the list from `409 ECR-DOC-0409 deleteHasAssigneeData`; `null` — another refusal (or none).
 */
export function lostDataLines(error: unknown, nameOf: PeriodName = periodNameOf): readonly LostDataRow[] | null {
  if (!(error instanceof EcrApiError)) return null;
  const details = error.problem.extensions2 ?? {};
  if (details['messageKey'] !== 'err.ECR-DOC-0409.deleteHasAssigneeData') return null;

  const rows = Array.isArray(details['lostData']) ? (details['lostData'] as readonly Record<string, unknown>[]) : [];

  return rows.map((row) => ({
    name: text(row['displayName']) || '—',
    place: [text(row['sheetCode']), text(row['tableCode']), typeof row['periodKey'] === 'number' ? nameOf(row['periodKey']) : '']
      .filter((part) => part !== '')
      .join(' · '),
    edits: typeof row['edits'] === 'number' ? row['edits'] : 0,
  }));
}

/** Edits of others that disappear too, but whose months or sheets the server does not show this person; `0` — none. */
export function lostDataHidden(error: unknown): number {
  if (lostDataLines(error) === null) return 0;
  const hidden = (error as EcrApiError).problem.extensions2?.['hiddenEdits'];

  return typeof hidden === 'number' ? hidden : 0;
}

function text(value: unknown): string {
  return typeof value === 'string' ? value : '';
}
