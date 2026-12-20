/*
 * Grant levels — separate from `SheetActions.tsx` (D-132, route budget): the project grant check
 * (`hasProjectGrant`) is needed by administrative pages too, which do not need the whole sheet action row.
 * `SheetActions.tsx` re-exports everything from here — existing imports do not change.
 */

/**
 * Grant levels are a **mirror** of `Ecr.Domain.Enums.GrantLevel`, in the same
 * ascending order (`None`=0 … `Manage`=5).
 *
 * ⛔ The order is the rule: `EditRules.CanSubmit` requires `>= Submit` (3), and
 * `EditRules.CanApprove` — `>= Approve` (4). Swapping two names here
 * means showing a button to someone the server will refuse, and hiding it from someone who
 * has the right.
 */
export const GrantOrder = ['None', 'Read', 'Write', 'Submit', 'Approve', 'Manage'] as const;

/** Grant level name as `/api/v1/me` returns it (`GetCurrentUserHandler`). */
export type GrantLevelName = (typeof GrantOrder)[number];

/** Whether the current level reaches the required one. */
export function meetsGrant(actual: GrantLevelName, required: GrantLevelName): boolean {
  return GrantOrder.indexOf(actual) >= GrantOrder.indexOf(required);
}
