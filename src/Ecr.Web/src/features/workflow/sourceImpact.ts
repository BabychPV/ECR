import { apiFetch, EcrApiError } from '@/api/client';
import type { components } from '@/api/schema';

/** B80 N5 (D-554): the impact of approving / returning a source sheet on dependent documents; the type is from the generated schema. */
export type SourceImpact = components['schemas']['SourceImpactDto'];

/** The impact confirmation that goes together with the action (`confirmedImpact`). */
export type ConfirmedImpact = Omit<components['schemas']['ConfirmedImpactRequest'], 'recalculateApproved'> & {
  /** ✎ Decision 19.11: "and approved" (a server permission); absent - as without the tick. */
  readonly recalculateApproved?: boolean;
};

export type SourceImpactAction = 'approve' | 'reopen' | 'edit';

/** Source sheets for which the person has already declined the edit reminder in this session (`document:sheet`). */
const suppressedEditNotices = new Set<string>();

/** ✎ Decision 19.11: "do not ask until the end of the session for this sheet" - session = the page lifetime. */
export function suppressEditNotice(documentId: number, sheetDefId: number): void {
  suppressedEditNotices.add(`${String(documentId)}:${String(sheetDefId)}`);
}

/** Whether the person has already declined the edit reminder of this sheet in this session. */
export function isEditNoticeSuppressed(documentId: number, sheetDefId: number): boolean {
  return suppressedEditNotices.has(`${String(documentId)}:${String(sheetDefId)}`);
}

/** For tests only: resets the reminder refusals. */
export function resetEditNoticeSuppression(): void {
  suppressedEditNotices.clear();
}

/** The answer of `POST …/source-impact/recalculate-approved`; the type is from the generated schema. */
export type RecalculateApprovedResult = components['schemas']['RecalculateApprovedDependentsResult'];

/**
 * ✎ Decision 19.11: an administrator explicitly asks to recalculate the APPROVED dependents too (after saving the edits). The permission, reason and
 * fingerprint are checked by the server; a refusal is an `EcrApiError` exception (403 / 422 / 409).
 */
export function recalculateApprovedDependents(
  documentId: number,
  at: { readonly sheetDefId: number; readonly periodKey: number; readonly months?: readonly number[] | undefined },
  hash: string,
  reason: string,
): Promise<RecalculateApprovedResult> {
  return apiFetch<RecalculateApprovedResult>(
    `/api/v1/documents/${String(documentId)}/source-impact/recalculate-approved`,
    {
      method: 'POST',
      // ✎ The edit months are the same ones with which the person saw the impact (otherwise the fingerprint would not match).
      body: JSON.stringify({ sheetDefId: at.sheetDefId, periodKey: at.periodKey, hash, reason, ...(at.months === undefined ? {} : { months: at.months }) }),
    },
  );
}

/**
 * The impact of an action on a source sheet. A sheet copy does not feed dependents - no request (`null`).
 *
 * ⚠ A request failure does NOT block the action: the server requires confirmation anyway (`409`), and the client then shows the dialog on refusal
 * (`impactRefusal`). So the error here is `null`, not an exception.
 */
export async function fetchSourceImpact(
  documentId: number,
  at: {
    readonly sheetDefId: number;
    readonly periodKey: number;
    readonly sheetCopyId: number | null;
    /** ✎ Months (1–12) of the monthly edit columns - only for `edit`; absent - the server assumes the whole year. */
    readonly months?: readonly number[] | undefined;
  },
  action: SourceImpactAction,
): Promise<SourceImpact | null> {
  if (at.sheetCopyId !== null) return null;

  const months = action === 'edit' && at.months !== undefined ? at.months.map((m) => `&months=${String(m)}`).join('') : '';
  try {
    const impact = await apiFetch<SourceImpact | undefined>(
      `/api/v1/documents/${String(documentId)}/source-impact?sheetDefId=${String(at.sheetDefId)}&periodKey=${String(at.periodKey)}&action=${action}${months}`,
    );

    return impact !== undefined && typeof impact === 'object' && 'required' in impact ? impact : null;
  } catch {
    return null;
  }
}

/**
 * ✎ D-5: the months (owner periods) the unsaved edits concern. The yearly page writes edits into the slice of the PAGE PERIOD
 * (the anchor, 202601), while the month is encoded by the COLUMN (`M05`): the server routes a monthly-column cell into the period of that month
 * (`PatchCellsHandler.MonthRouting`), the rest into the anchor. Here is the same rule as in the month state chip in the grid
 * (`monthColumnsOf`): a column known to `submission-target.monthColumns` gives its own `periodKey`; any other - the slice period.
 *
 * ⚠ The edit slice does not know `tableDefId` (only `tableInstanceId`), so the column is looked up by code among the monthly columns of the sheet.
 */
export function editedPeriods(
  slices: readonly { readonly periodKey: number; readonly edits: readonly { readonly columnCode: string }[] }[],
  monthColumns: readonly { readonly columnCode: string; readonly periodKey: number }[] | undefined,
): number[] {
  const owner = new Map<string, number>();
  for (const month of monthColumns ?? []) owner.set(month.columnCode, month.periodKey);

  const periods = new Set<number>();
  for (const slice of slices) {
    for (const edit of slice.edits) periods.add(owner.get(edit.columnCode) ?? slice.periodKey);
  }

  return [...periods];
}

/**
 * ✎ Months (1–12) of the unsaved edits by the sheet's MONTHLY columns (`submission-target.monthColumnCodes` - a template fact, present also in the
 * yearly HSE400 project, where `monthColumns` are empty). If at least one edit is not in a monthly column (a yearly value, a code, a row) -
 * `undefined`: the edit months are unknown, the server will show the whole year - the same as the cascade will calculate it (D-572).
 */
export function editedMonths(
  slices: readonly { readonly edits: readonly { readonly columnCode: string }[] }[],
  monthColumnCodes: readonly { readonly columnCode: string; readonly monthNumber: number }[] | null | undefined,
): number[] | undefined {
  const monthOf = new Map<string, number>();
  for (const column of monthColumnCodes ?? []) monthOf.set(column.columnCode, column.monthNumber);

  const months = new Set<number>();
  for (const slice of slices) {
    for (const edit of slice.edits) {
      const month = monthOf.get(edit.columnCode);
      if (month === undefined) return undefined;
      months.add(month);
    }
  }

  return months.size > 0 ? [...months].sort((a, b) => a - b) : undefined;
}

/** F09: edits of one period of the sheet and whom they reach. `months` - of the columns edited in it; absent - not known. */
export interface EditImpact {
  readonly periodKey: number;
  readonly months: readonly number[] | undefined;
  readonly impact: SourceImpact;
}

/** F09: the months of two edits together; when either is unknown, so is the result (the server takes the whole year). */
export function joinMonths(a: readonly number[] | undefined, b: readonly number[] | undefined): number[] | undefined {
  return a === undefined || b === undefined ? undefined : [...new Set([...a, ...b])].sort((x, y) => x - y);
}

/** F09: whether a request for `asked` months covers `wanted`; absent - the whole year. */
export function holdsMonths(asked: readonly number[] | undefined, wanted: readonly number[] | undefined): boolean {
  return asked === undefined || (wanted !== undefined && wanted.every((month) => asked.includes(month)));
}

/** F09: the impact of several edits as one window shows it: each dependent period once. The fingerprints stay with their parts. */
export function joinedImpact(parts: readonly EditImpact[]): SourceImpact | null {
  const first = parts[0]?.impact;
  if (first === undefined || parts.length === 1) return first ?? null;

  const consumers = new Map<string, SourceImpact['consumers'][number]>();
  let { dependentCount, approvedCount } = first;
  for (const consumer of first.consumers) consumers.set(consumerKey(consumer), consumer);
  for (const { impact } of parts.slice(1)) {
    const seen = impact.consumers.filter((consumer) => consumers.has(consumerKey(consumer)));
    dependentCount += impact.dependentCount - seen.length;
    approvedCount += impact.approvedCount - seen.filter((consumer) => consumer.approved).length;
    for (const consumer of impact.consumers) if (!consumers.has(consumerKey(consumer))) consumers.set(consumerKey(consumer), consumer);
  }

  return { ...first, consumers: [...consumers.values()], dependentCount, approvedCount };
}

function consumerKey(consumer: SourceImpact['consumers'][number]): string {
  return `${String(consumer.documentId)}-${String(consumer.periodKey)}-${consumer.bindingCode}`;
}

/** A server refusal because of the impact on dependents (`ECR-SRC-0409` / `ECR-SRC-0422`)? Then the impact dialog opens on the refusal. */
export function impactRefusal(error: unknown): string | null {
  if (!(error instanceof EcrApiError)) return null;
  const code = error.problem.errorCode;

  return code === 'ECR-SRC-0409' || code === 'ECR-SRC-0422' ? code : null;
}
