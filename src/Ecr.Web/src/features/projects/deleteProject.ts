import { useMutation, useQueryClient, type UseMutationResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { noteProject, projectsQuery } from './allProjects';

/**
 * ✎ UAT 08.11 (c): deleting a project — `DELETE /api/v1/projects/{id}`. The server allows only a DRAFT without documents
 * and without history (Manage grant, an entry in the change log); otherwise — `409 ECR-PRD-0409` with a condition key
 * (`deleteNotDraft` with the state and document count, `deleteHasDocuments`, `deleteHasHistory`).
 *
 * Consumer — the project's Lifecycle tab (`ProjectLifecycleTab`, "Delete draft project…", row c1).
 */
export function deleteProject(projectId: number): Promise<void> {
  return apiFetch<void>(`/api/v1/projects/${String(projectId)}`, { method: 'DELETE' });
}

/** Project deletion as a mutation; after success the project list is re-read. */
export function useDeleteProject(onDeleted?: () => void): UseMutationResult<void, unknown, number> {
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: deleteProject,
    // L9-01: the refusal (409 ECR-PRD-0409) is shown by the consumer itself (`ProjectLifecycleTab`, `showApiError`).
    meta: { handled: true },
    // F318: the dialog closes on the answer; the list without the project is not waited for.
    onSuccess: (_answer, projectId) => {
      onDeleted?.();
      noteProject(queryClient, projectId, null);
      void queryClient.invalidateQueries({ queryKey: projectsQuery.queryKey });
    },
  });
}
