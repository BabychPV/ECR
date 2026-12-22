import { EcrApiError } from '@/api/client';

// Apart from `splitModel.ts`: the grid needs only this part at once, the rest of the model loads with the permit marks.

/** j3: `422 ECR-CELL-4225 splitRequired` — the named row and month cells to split. */
export interface SplitRefusal {
  readonly rowKey: string;
  readonly month: string;
  readonly cells: readonly { rowKey: string; columnCode: string }[];
}

export function splitRefusalOf(error: unknown): SplitRefusal | null {
  if (!(error instanceof EcrApiError) || error.problem.errorCode !== 'ECR-CELL-4225') return null;

  const ext = error.problem.extensions2 ?? {};
  const cells = (Array.isArray(ext['cells']) ? (ext['cells'] as unknown[]) : [])
    .map((raw) => (typeof raw === 'object' && raw !== null ? (raw as Record<string, unknown>) : {}))
    .filter((raw) => typeof raw['rowKey'] === 'string' && typeof raw['columnCode'] === 'string')
    .map((raw) => ({ rowKey: raw['rowKey'] as string, columnCode: raw['columnCode'] as string }));
  const rowKey = typeof ext['rowKey'] === 'string' ? ext['rowKey'] : (cells[0]?.rowKey ?? '');
  if (cells.length === 0 && rowKey === '') return null;

  return { rowKey, month: typeof ext['month'] === 'string' ? ext['month'] : '', cells };
}
