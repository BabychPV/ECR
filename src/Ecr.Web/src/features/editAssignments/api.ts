import { useMutation, useQuery, useQueryClient, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import { invalidateSlices } from '@/features/grid/sliceCache';
import type {
  ApplyEditorSetRequest,
  Candidate,
  CopyAssignmentRequest,
  DocumentOwner,
  EditAssignment,
  EditAssignmentBatch,
  EditAssignmentsList,
  EditorSet,
  MyEditAssignmentsView,
  ReturnAssignmentRequest,
  SaveEditorSetRequest,
  TransferOwnerRequest,
  UpsertAssignmentRequest,
  ValidateAssignmentRequest,
} from './types';

/** The shortest request to `candidates` (design §6: `q` ≥ 2). */
export const MinCandidateQuery = 2;

/*
 * ⛔ Addresses are LITERALS in the call itself (a template string with `${…}`), not `base(documentId)` + a suffix: the guard
 * `EndpointCoverageTests` reads the code with a regular expression and through a helper function saw no call (9 server
 * actions stayed «without a consumer»). The method is also a literal `method: '…'` next to the address. Conformance to the schema
 * (method, path, body) is guarded by `__tests__/api.contract.test.ts`.
 */

export function getEditAssignments(documentId: number): Promise<EditAssignmentsList> {
  return apiFetch<EditAssignmentsList>(`/api/v1/documents/${String(documentId)}/edit-assignments`);
}

/** Idempotent upsert by the slice key (`POST`, not `PUT`); an existing handover needs `baseVersion`. */
export function upsertEditAssignment(documentId: number, request: UpsertAssignmentRequest): Promise<EditAssignment> {
  return apiFetch<EditAssignment>(`/api/v1/documents/${String(documentId)}/edit-assignments`, {
    method: 'POST',
    body: JSON.stringify(request),
  });
}

export function deleteEditAssignment(documentId: number, id: number): Promise<void> {
  return apiFetch<void>(`/api/v1/documents/${String(documentId)}/edit-assignments/${String(id)}`, { method: 'DELETE' });
}

export function validateEditAssignment(documentId: number, id: number, baseVersion: string): Promise<EditAssignment> {
  const body: ValidateAssignmentRequest = { baseVersion };

  return apiFetch<EditAssignment>(`/api/v1/documents/${String(documentId)}/edit-assignments/${String(id)}/validate`, {
    method: 'POST',
    body: JSON.stringify(body),
  });
}

export function returnEditAssignment(documentId: number, id: number, body: ReturnAssignmentRequest): Promise<EditAssignment> {
  return apiFetch<EditAssignment>(`/api/v1/documents/${String(documentId)}/edit-assignments/${String(id)}/return`, {
    method: 'POST',
    body: JSON.stringify(body),
  });
}

/** «Repeat for the next month»: the composition is copied with `Assigned` states. */
export function copyEditAssignment(documentId: number, body: CopyAssignmentRequest): Promise<EditAssignmentBatch> {
  return apiFetch<EditAssignmentBatch>(`/api/v1/documents/${String(documentId)}/edit-assignments/copy`, {
    method: 'POST',
    body: JSON.stringify(body),
  });
}

/** Handover by a saved set to several slices in one call (atomic on the server). */
export function applyEditorSet(documentId: number, body: ApplyEditorSetRequest): Promise<EditAssignmentBatch> {
  return apiFetch<EditAssignmentBatch>(`/api/v1/documents/${String(documentId)}/edit-assignments/apply-set`, {
    method: 'POST',
    body: JSON.stringify(body),
  });
}

export function getCandidates(documentId: number, q: string): Promise<readonly Candidate[]> {
  return apiFetch<readonly Candidate[]>(
    `/api/v1/documents/${String(documentId)}/edit-assignments/candidates?q=${encodeURIComponent(q)}`,
  );
}

/** D-443: document ownership transfer (owner or project manager; the server also checks the new owner). */
export function transferDocumentOwner(documentId: number, newOwnerUserId: number): Promise<DocumentOwner> {
  const body: TransferOwnerRequest = { newOwnerUserId };

  return apiFetch<DocumentOwner>(`/api/v1/documents/${String(documentId)}/owner`, {
    method: 'POST',
    body: JSON.stringify(body),
  });
}

export function getEditorSets(): Promise<readonly EditorSet[]> {
  return apiFetch<readonly EditorSet[]>('/api/v1/me/editor-sets');
}

export function createEditorSet(body: SaveEditorSetRequest): Promise<EditorSet> {
  return apiFetch<EditorSet>('/api/v1/me/editor-sets', { method: 'POST', body: JSON.stringify(body) });
}

/** Change of the set's composition/name; `baseVersion` - from `EditorSet.version`. */
export function updateEditorSet(id: number, body: SaveEditorSetRequest): Promise<EditorSet> {
  return apiFetch<EditorSet>(`/api/v1/me/editor-sets/${String(id)}`, { method: 'PUT', body: JSON.stringify(body) });
}

export function deleteEditorSet(id: number): Promise<void> {
  return apiFetch<void>(`/api/v1/me/editor-sets/${String(id)}`, { method: 'DELETE' });
}

/** Empty response: no handovers or the server cannot return them yet. */
const NoAssignments: MyEditAssignmentsView = { assignedToMe: [], awaitingMyValidation: [], sentByMe: [] };

/**
 * «My» handovers of all documents: `{assignedToMe, awaitingMyValidation}` - the single shape for «My tasks» (5c) and the executor
 * strip (5b; it filters by `documentId` on the client).
 *
 * ⚠ `404`/`403` = «the feature is not available for this user/stand» (the EA-4 server is not merged yet, or handovers are disabled):
 * this is an empty state, not an error. Without it every open «My tasks» drawer would write «failed to load»
 * to everyone. Other failures (5xx, network) remain an error.
 */
export async function getMyEditAssignments(): Promise<MyEditAssignmentsView> {
  try {
    // 204/empty body gives `null`: accessing `dto.assignedToMe` would throw a TypeError instead of an empty state.
    const dto = await apiFetch<MyEditAssignmentsView | null>('/api/v1/me/edit-assignments');

    return {
      assignedToMe: dto?.assignedToMe ?? [],
      awaitingMyValidation: dto?.awaitingMyValidation ?? [],
      sentByMe: dto?.sentByMe ?? [],
    };
  } catch (error) {
    if (error instanceof EcrApiError && (error.problem.status === 404 || error.problem.status === 403)) return NoAssignments;

    throw error;
  }
}

/** Polling while the «My tasks» drawer is open - once a minute; closed - only on focus/navigation. */
const OpenedPollMs = 60_000;

/**
 * Own handovers (one cache key `editAssignments.mine()` for the drawer and the strip: one request, not two).
 * The state is changed by another person (the owner returns or validates): without a refetch on focus the strip would lie until F5.
 */
export function useMyEditAssignments(opened = false): UseQueryResult<MyEditAssignmentsView> {
  return useQuery({
    queryKey: queryKeys.editAssignments.mine(),
    queryFn: getMyEditAssignments,
    refetchOnWindowFocus: true,
    refetchInterval: opened ? OpenedPollMs : false,
    staleTime: opened ? 0 : 30_000,
  });
}

/** `POST …/{id}/fill`: only the executor themselves, idempotent (design §6). */
export function fillEditAssignment(documentId: number, id: number): Promise<EditAssignment> {
  return apiFetch<EditAssignment>(`/api/v1/documents/${String(documentId)}/edit-assignments/${String(id)}/fill`, {
    method: 'POST',
  });
}

/**
 * ✎ access-gaps AC-19 `POST …/{id}/reassign-issuer`: the issuer is disabled — the handover does not apply; re-bind to the document
 * owner (owner mode) or to oneself (Legacy). Audit event on the server.
 */
export function reassignEditAssignmentIssuer(documentId: number, id: number): Promise<EditAssignment> {
  return apiFetch<EditAssignment>(
    `/api/v1/documents/${String(documentId)}/edit-assignments/${String(id)}/reassign-issuer`,
    { method: 'POST' },
  );
}

/** ✎ P-1129-ACCESS (AC-9) `POST …/{id}/recall`: recall what was sent to the owner — only the executor themselves, before approval. */
export function recallEditAssignment(documentId: number, id: number): Promise<EditAssignment> {
  return apiFetch<EditAssignment>(`/api/v1/documents/${String(documentId)}/edit-assignments/${String(id)}/recall`, {
    method: 'POST',
  });
}

/** «Recall»: the same re-reads as after «Filled» (cells are open again). */
export function useRecallEditAssignment(documentId: number, periodKey: number) {
  const queryClient = useQueryClient();

  return useMutation({
    meta: { handled: true },
    mutationFn: (assignmentId: number) => recallEditAssignment(documentId, assignmentId),
    onSettled: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.editAssignments.mine() });
      await invalidateSlices(queryClient, { documentId, periodKey });
    },
  });
}

/**
 * The «Filled» checkbox. After success the own handovers and document slices are re-read: `cellPermissions` became
 * `AssignmentFilled`. ⚠ `meta.handled`: the error is shown by the call (`mutate({onError})`), a second one from the net is not needed.
 */
export function useFillEditAssignment(documentId: number, periodKey: number) {
  const queryClient = useQueryClient();

  return useMutation({
    meta: { handled: true },
    mutationFn: (assignmentId: number) => fillEditAssignment(documentId, assignmentId),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: queryKeys.editAssignments.mine() });
      await invalidateSlices(queryClient, { documentId, periodKey });
    },
  });
}
