import { formatMonthName } from '@/shared/format';
import { periodNameOf, type PeriodName } from '@/features/documents/documentPeriod';
import { t } from '@/shared/i18n';
import type { AssignmentLevel, AssignmentSlice, EditAssignment, MyEditAssignmentsView } from './types';

/** Handover level; a response without the field (old server) — `Write`, i.e. a month handover. */
export function levelOf(a: Pick<EditAssignment, 'level'>): AssignmentLevel {
  return a.level ?? 'Write';
}

/**
 * Participant level label. ⛔ Keys as literals in each branch (the `EndpointCoverageTests` guard does not see keys
 * composed with a template string).
 */
export function levelLabel(level: AssignmentLevel): string {
  if (level === 'Read') return t('editAssign.level.Read');
  if (level === 'Submit') return t('editAssign.level.Submit');
  if (level === 'Approve') return t('editAssign.level.Approve');

  return t('editAssign.level.Write');
}

/** Month handover (the «Filled → Validated/Returned» cycle, «next month»), not a participant of another level. */
export function isHandoff(a: Pick<EditAssignment, 'level'>): boolean {
  return levelOf(a) === 'Write';
}

/** Slice with all four selectors (the schema requires all keys; `null` = unrestricted). */
export function makeSlice(parts: Partial<AssignmentSlice> = {}): AssignmentSlice {
  return { sheetCode: null, tableCode: null, monthNumber: null, periodKey: null, ...parts };
}

/** Identical slices: comparison by four selectors, `undefined` ≡ `null`. */
export function sameSlice(a: AssignmentSlice, b: AssignmentSlice): boolean {
  return (
    (a.sheetCode ?? null) === (b.sheetCode ?? null)
    && (a.tableCode ?? null) === (b.tableCode ?? null)
    && (a.monthNumber ?? null) === (b.monthNumber ?? null)
    && (a.periodKey ?? null) === (b.periodKey ?? null)
  );
}

/** Slice label: «January», «January · sheet AIR», «Whole document». */
export function sliceLabel(slice: AssignmentSlice, nameOf: PeriodName = periodNameOf): string {
  const parts: string[] = [];

  if (slice.monthNumber != null) parts.push(formatMonthName(slice.monthNumber));
  if (slice.periodKey != null) parts.push(nameOf(slice.periodKey));
  if (slice.sheetCode != null) parts.push(t('editAssign.sliceSheet', { sheet: slice.sheetCode }));
  if (slice.tableCode != null) parts.push(t('editAssign.sliceTable', { table: slice.tableCode }));

  return parts.length === 0 ? t('editAssign.sliceAll') : parts.join(' · ');
}

/** Row order: by month/period, then by codes. */
export function compareAssignments(a: EditAssignment, b: EditAssignment): number {
  const key = (x: EditAssignment): number => x.slice.periodKey ?? (x.slice.monthNumber ?? 0);

  return key(a) - key(b) || sliceLabel(a.slice).localeCompare(sliceLabel(b.slice));
}

/** Next month of the same slice; `null` — the slice is not monthly or it is December (the year is changed by another action). */
export function nextMonthSlice(slice: AssignmentSlice): AssignmentSlice | null {
  if (slice.monthNumber == null || slice.monthNumber >= 12 || slice.periodKey != null) return null;

  return { ...slice, monthNumber: slice.monthNumber + 1 };
}

/** Number of handovers awaiting the owner's validation (the «Awaiting validation» chip). */
export function awaitingValidationCount(assignments: readonly EditAssignment[]): number {
  return assignments.filter((a) => a.status === 'Filled').length;
}

/**
 * Handover document address (for «My tasks»).
 *
 * ⛔ A literal, not `generatePath` (`features` do not import `app`, like `myTaskDocumentHref`).
 * For «Validate…» - the document handovers drawer (`?panel=edit-assignments`, DESIGN §8).
 */
export function editAssignmentHref(documentId: number, validate: boolean): string {
  const base = `/documents/${String(documentId)}`;

  return validate ? `${base}?panel=edit-assignments` : base;
}

/** How many rows in «My tasks» require action (do + validate): an indicator separate from «active tasks». */
export function pendingEditAssignmentCount(data: MyEditAssignmentsView | undefined): number {
  return (data?.assignedToMe.length ?? 0) + (data?.awaitingMyValidation.length ?? 0);
}
