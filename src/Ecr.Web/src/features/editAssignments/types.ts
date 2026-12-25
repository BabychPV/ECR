import type { components } from '@/api/schema';

/**
 * Contract of «month handover» (EA-5): ONLY aliases of the generated schema (`D-137`) - the field shape comes from the
 * server (`DocumentEditAssignmentsController`), not guessed. The test `api.contract.test.ts` checks every `api.ts`
 * call against the schema (method, path, body).
 */
type Schemas = components['schemas'];

/** Handover slice: all four selectors present, `null` = «unrestricted» (none = the whole document). */
export type AssignmentSlice = Schemas['EditAssignmentSliceDto'];

export type EditAssignment = Schemas['EditAssignmentDto'];
export type EditAssignmentsList = Schemas['EditAssignmentListDto'];
export type AssignmentRecipient = Schemas['EditAssignmentRecipientDto'];
export type Candidate = Schemas['EditAssignmentCandidateDto'];
export type Candidates = Schemas['EditAssignmentCandidatesDto'];
export type EditorSet = Schemas['EditorSetDto'];
export type EditorSetMember = Schemas['EditorSetMemberDto'];
export type UpsertAssignmentRequest = Schemas['UpsertEditAssignmentRequest'];
export type ReturnAssignmentRequest = Schemas['ReturnEditAssignmentRequest'];
export type ValidateAssignmentRequest = Schemas['ValidateEditAssignmentRequest'];
export type CopyAssignmentRequest = Schemas['CopyEditAssignmentRequest'];
export type ApplyEditorSetRequest = Schemas['ApplyEditorSetRequest'];
export type SaveEditorSetRequest = Schemas['SaveEditorSetRequest'];
export type EditAssignmentBatch = Schemas['EditAssignmentBatchDto'];

/**
 * D-443: document participant level (`Read` | `Write` | `Submit` | `Approve`) and scope (`Document` | `Sheet` |
 * `Table`). `Write` — the former month handover (the «Filled → Validated» cycle); the rest — without month and period.
 */
export type AssignmentLevel = Schemas['EditAssignmentLevel'];
export type AssignmentScope = Schemas['EditAssignmentScope'];

/** Levels in ascending order (the order of the choice buttons). */
export const AssignmentLevels: readonly AssignmentLevel[] = ['Read', 'Write', 'Submit', 'Approve'];

/** D-443: document owner transfer. */
export type TransferOwnerRequest = Schemas['TransferDocumentOwnerRequest'];
export type DocumentOwner = Schemas['DocumentOwnerDto'];

/** Row of «my» handovers («My tasks» drawer, executor strip). */
export type MyEditAssignment = Schemas['MyEditAssignmentDto'];
export type MyEditAssignmentsView = Schemas['MyEditAssignmentsDto'];

/**
 * The `status` value on the server is a string; the client narrows it to the known ones (an unknown one is drawn neutrally).
 * Derived slice status: `Open`/`Assigned`/`InProgress`/`Filled`/`Validated`/`Returned`.
 */
export type AssignmentStatus = 'Open' | 'Assigned' | 'InProgress' | 'Filled' | 'Validated' | 'Returned';

export type RecipientStatus = 'Assigned' | 'Filled' | 'Returned';

/** Limit of the return text/note (design §5: `reasonTooLong` > 500). */
export const ReturnReasonMaxLength = 500;
