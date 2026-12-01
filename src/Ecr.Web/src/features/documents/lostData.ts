import { EcrApiError } from '@/api/client';
import { formatPeriodKey } from '@/shared/format';

/** Рядок «чиї дані зникнуть» для діалогу видалення. */
export interface LostDataRow {
  readonly name: string;
  /** Аркуш · таблиця · період (аркуш, якого людина не бачить, сервер не називає). */
  readonly place: string;
  readonly edits: number;
}

/**
 * ✎ P-1129-ACCESS (R1): перелік із `409 ECR-DOC-0409 deleteHasAssigneeData`; `null` — відмова інша (чи її немає).
 */
export function lostDataLines(error: unknown): readonly LostDataRow[] | null {
  if (!(error instanceof EcrApiError)) return null;
  const details = error.problem.extensions2 ?? {};
  if (details['messageKey'] !== 'err.ECR-DOC-0409.deleteHasAssigneeData') return null;

  const rows = Array.isArray(details['lostData']) ? (details['lostData'] as readonly Record<string, unknown>[]) : [];

  return rows.map((row) => ({
    name: text(row['displayName']) || '—',
    place: [text(row['sheetCode']), text(row['tableCode']), typeof row['periodKey'] === 'number' ? formatPeriodKey(row['periodKey']) : '']
      .filter((part) => part !== '')
      .join(' · '),
    edits: typeof row['edits'] === 'number' ? row['edits'] : 0,
  }));
}

function text(value: unknown): string {
  return typeof value === 'string' ? value : '';
}
