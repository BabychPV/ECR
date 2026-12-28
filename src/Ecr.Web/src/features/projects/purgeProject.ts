import { useMutation, useQuery, useQueryClient, type UseMutationResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { ProjectPurgePreviewDto, PurgeProjectRequest } from '@/api/types';
import { noteProject, projectsQuery } from './allProjects';

/**
 * ✎ 25.11: deleting a project WITH its data (human: delete active projects through the interface).
 *
 * - `GET /api/v1/projects/{id}/deletion-preview` — what will disappear (documents with keys, counts, months) and what blocks
 *   (`blocker`: archive B69 or dependent documents of other projects B80);
 * - `POST /api/v1/projects/{id}/purge` — the typed code and a mandatory reason; the right `Project.DeleteWithData`.
 *
 * Consumer — `PurgeProjectModal` (the project's Lifecycle tab).
 */
export function purgePreviewQuery(projectId: number, enabled: boolean) {
  return {
    queryKey: ['projects', projectId, 'deletion-preview'] as const,
    queryFn: () => apiFetch<ProjectPurgePreviewDto>(`/api/v1/projects/${String(projectId)}/deletion-preview`),
    enabled,
    // ⚠ Counts must be fresh at the moment the dialog opens.
    staleTime: 0,
    gcTime: 0,
  };
}

export function usePurgePreview(projectId: number, enabled: boolean) {
  return useQuery(purgePreviewQuery(projectId, enabled));
}

export function purgeProject(projectId: number, request: PurgeProjectRequest): Promise<void> {
  return apiFetch<void>(`/api/v1/projects/${String(projectId)}/purge`, {
    method: 'POST',
    body: JSON.stringify(request),
  });
}

/** The delete mutation; after success the project list is re-read. The refusal is shown by the consumer (`meta.handled`). */
export function usePurgeProject(
  projectId: number,
  onDeleted?: () => void,
): UseMutationResult<void, unknown, PurgeProjectRequest> {
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: (request: PurgeProjectRequest) => purgeProject(projectId, request),
    meta: { handled: true },
    // F318: the dialog closes on the answer; the list without the project is not waited for.
    onSuccess: () => {
      onDeleted?.();
      noteProject(queryClient, projectId, null);
      void queryClient.invalidateQueries({ queryKey: projectsQuery.queryKey });
    },
    // ✎ b29 AC-5: a mid-way failure in batches — the list and preview are re-read: the project is marked "deletion not finished",
    // the preview shows "deleted N of M" and a "Continue deletion" button (the same action).
    onError: async () => {
      await queryClient.invalidateQueries({ queryKey: projectsQuery.queryKey });
    },
  });
}
