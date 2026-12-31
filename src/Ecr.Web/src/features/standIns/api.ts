import { useMutation, useQuery, useQueryClient, type QueryClient, type UseMutationResult, type UseQueryResult } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { queryKeys } from '@/api/queryKeys';
import type { components } from '@/api/schema';

export type StandIn = components['schemas']['OwnerStandInDto'];
export type MyStandIns = components['schemas']['MyStandInsDto'];
export type ProjectStandIns = components['schemas']['ProjectStandInsDto'];
type DocumentPage = components['schemas']['PagedResultOfDocumentSummary'];
export type SetStandIn = components['schemas']['CreateOwnerStandInRequest'];
export type ChangeStandIn = components['schemas']['ChangeOwnerStandInRequest'];
export type StandInCandidates = components['schemas']['EditAssignmentCandidatesDto'];

/** The shortest part of a name the server searches by. */
export const MinPersonQuery = 2;

/** The page and the header ask again at most once a minute; a change of an entry clears the answer at once. */
const FreshMs = 60_000;

/** ⛔ Asked beside the lists and the menu of everybody: an answer of another shape is an error of this question and never takes the page down. */
async function getMyStandIns(): Promise<MyStandIns> {
  const mine = await apiFetch<MyStandIns | null>('/api/v1/me/stand-ins');
  if (![mine?.forMe, mine?.byMe, mine?.projects].every(Array.isArray)) throw new TypeError('The answer about stand-ins has no lists.');
  return mine as MyStandIns;
}

/** Who works in place of the reader, and in whose place the reader works. */
export function useMyStandIns(enabled = true): UseQueryResult<MyStandIns> {
  return useQuery({
    queryKey: queryKeys.standIns.mine(),
    queryFn: getMyStandIns,
    enabled,
    staleTime: FreshMs,
  });
}

/** The entries of one project. */
export function useProjectStandIns(projectId: number, enabled = true): UseQueryResult<ProjectStandIns> {
  return useQuery({
    queryKey: queryKeys.standIns.project(projectId),
    queryFn: () => apiFetch<ProjectStandIns>(`/api/v1/projects/${String(projectId)}/stand-ins`),
    enabled,
  });
}

/** People who may be set, by a part of the name. */
export function getStandInCandidates(projectId: number, ownerUserId: number, q: string): Promise<StandInCandidates> {
  return apiFetch<StandInCandidates>(
    `/api/v1/projects/${String(projectId)}/stand-ins/candidates?ownerUserId=${String(ownerUserId)}&q=${encodeURIComponent(q)}`,
  );
}

/** Documents of the owner, to choose from: the first page of the usual list; the rest is found by typing. */
export function getStandInDocuments(projectId: number, ownerUserId: number, q: string): Promise<DocumentPage> {
  return apiFetch<DocumentPage>(
    `/api/v1/documents?limit=50&projectId=${String(projectId)}&ownerUserId=${String(ownerUserId)}&q=${encodeURIComponent(q)}`,
  );
}

function setStandIn(projectId: number, body: SetStandIn): Promise<StandIn> {
  return apiFetch<StandIn>(`/api/v1/projects/${String(projectId)}/stand-ins`, { method: 'POST', body: JSON.stringify(body) });
}

function changeStandIn(id: number, body: ChangeStandIn): Promise<StandIn> {
  return apiFetch<StandIn>(`/api/v1/stand-ins/${String(id)}`, { method: 'PUT', body: JSON.stringify(body) });
}

function endStandIn(id: number): Promise<StandIn> {
  return apiFetch<StandIn>(`/api/v1/stand-ins/${String(id)}/end`, { method: 'POST' });
}

/** What the dialog saves: a new entry, or all the terms of the present one. */
export type SaveStandIn =
  | { readonly projectId: number; readonly set: SetStandIn }
  | { readonly id: number; readonly change: ChangeStandIn };

/** Lists of documents show whose place the reader works in, so they are read again as well. */
async function refresh(queries: QueryClient): Promise<void> {
  await Promise.all([
    queries.invalidateQueries({ queryKey: queryKeys.standIns.all() }),
    queries.invalidateQueries({ queryKey: ['documents'] }),
    queries.invalidateQueries({ queryKey: ['document'] }),
  ]);
}

export function useSaveStandIn(): UseMutationResult<StandIn, Error, SaveStandIn> {
  const queries = useQueryClient();

  return useMutation({
    mutationFn: (save: SaveStandIn) => ('id' in save ? changeStandIn(save.id, save.change) : setStandIn(save.projectId, save.set)),
    onSuccess: () => refresh(queries),
    meta: { handled: true },
  });
}

export function useEndStandIn(): UseMutationResult<StandIn, Error, number> {
  const queries = useQueryClient();

  return useMutation({ mutationFn: endStandIn, onSuccess: () => refresh(queries), meta: { handled: true } });
}
