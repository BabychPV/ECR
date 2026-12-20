import { isAllowed } from './transitions';

/**
 * Whether a sheet is editable in this state - a separate module, not from `SheetActions` (✎ debt-1110, budget D-132):
 * `DocumentPage` takes only these two rules, while a static import of `SheetActions` dragged the whole action model
 * of the sheet (~8.5 KB of raw code) into the route chunk, although the page loads the action panel itself lazily. `SheetActions` re-exports them.
 */

/** Whether the sheet in this state must be available for editing. */
export function isEditable(state: string): boolean {
    // A submitted and an approved sheet is not edited: to change the numbers the sheet is returned
    // to work by a separate action with a reason (`FR-5.20a`).
  return !isAllowed('approve', state) && !isAllowed('reopen', state);
}

/**
 * Whether the decision about the sheet (Approve/Reject) in this state is known only by the SERVER (route, step, role, grant) -
 * `GET …/approver-edit`. ✎ P-1201-SUBMIT-LOCK: nobody can edit a submitted one (D-442 cancelled).
 */
export function editsDeferToServer(state: string): boolean {
  return state === 'Submitted';
}
