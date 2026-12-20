/**
 * Sheet workflow transitions: a **mirror of the domain**, not a second rule.
 *
 * ⛔ The source of truth is `src/Ecr.Domain/Entities/Documents/ApprovalState.cs`:
 * that is where `Submit`, `Approve`, `Reject` and `Reopen` refuse with
 * `ECR-DOC-0409`, and the server remains the one that decides. Here is the answer
 * to a different question: **which button to show at all**. An "Approve" button on a
 * draft is not an access error but a promise the sheet state does not keep.
 *
 * ⚠ There is one table for the whole client and it is kept out of the components on purpose. Spread
 * across the places of use, it would silently diverge from the domain, and checking
 * that would only be possible by clicking. The guard `Клієнтські_переходи_збігаються_з_доменом`
 * reads both files and fails as soon as they diverge.
 *
 * ⚠ There is no scalar document status (`D-93`): the state lives on the pair
 * `sheet × period`, and every action addresses exactly that.
 */

/** Sheet state for a period; values come from the server as is. */
export type SheetState = 'Draft' | 'Submitted' | 'Approved' | 'Rejected';

/** Workflow action. */
export type WorkflowAction = 'submit' | 'approve' | 'reject' | 'reopen' | 'recall';

/**
 * States in which an action makes sense.
 *
 * ⛔ These are NOT permissions. A permission says whether the person may at all; the state says whether there is
 * anything to do. Both conditions are needed and neither replaces the other: the approval route
 * is computed by the server (`IAccessDecisionService.CanApproveAsync`), and the client does not
 * reproduce it, which is why there is no mention of roles here.
 */
export const AllowedIn: Readonly<Record<WorkflowAction, readonly SheetState[]>> = {
  // A draft or a rejected sheet can be submitted: resubmitting a submitted one
  // would overwrite the moment and author the slice rests on (ФВ-5.7).
  submit: ['Draft', 'Rejected'],

  // Approve and reject: only for submitted.
  approve: ['Submitted'],
  reject: ['Submitted'],

  // Return to work: submitted or approved; resubmission creates a
  // NEW slice, the old one stays forever (ФВ-9.17).
  reopen: ['Submitted', 'Approved'],

  // Recall: only submitted (`BE-31`). ⚠ State is not the whole condition: "author of the submission"
  // and "no step signed" are decided by the server (`GET …/recall`), not by this table.
  recall: ['Submitted'],
};

/** Whether the action makes sense in this state. */
export function isAllowed(action: WorkflowAction, state: string): boolean {
  return (AllowedIn[action] as readonly string[]).includes(state);
}

/**
 * Actions that require a reason.
 *
 * ⛔ A reason is mandatory in the domain (`ECR-DOC-0422`), and the interface must ask for it,
 * not the server's refusal. A rejection without an explanation returns the work to someone who does not
 * know what to fix, and the cycle repeats (ФВ-5.15).
 */
export const NeedsReason: readonly WorkflowAction[] = ['reject', 'reopen', 'recall'];

/** Whether a reason is needed for the action. */
export function needsReason(action: WorkflowAction): boolean {
  return NeedsReason.includes(action);
}
