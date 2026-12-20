import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { hasText, t } from '@/shared/i18n';

type Schemas = components['schemas'];

/**
 * ✎ project-window (stage 5): typed calls for the project's year rollover — state and the "Create next year
 * draft" action. Screens — `NextYearPanel` (Lifecycle) and `ProjectRolloverSection` (General); rights are checked by the server.
 *
 * ⚠ Types come straight from the schema: there are no handwritten copies of responses here.
 */
export type ProjectRolloverView = Schemas['ProjectRolloverView'];
export type ProjectRolloverNeighbour = Schemas['ProjectRolloverNeighbour'];
export type ProjectRolloverStatus = Schemas['ProjectRolloverStatus'];
export type ProjectRolloverCopySummary = Schemas['ProjectRolloverCopySummary'];

/**
 * ✎ §8.5: the key of the project's year rollover state — OUTSIDE the `['projects']` prefix (guard `projectsQueryKey.guard`). Screens
 * invalidate it themselves after activation, creating a successor and changing settings.
 */
export const projectRolloverKey = (projectId: number): readonly ['project-rollover', number] => ['project-rollover', projectId];

/**
 * ✎ 15.12: explanation of a rollover row (what was not carried over, why not created) in the interface language — by `messageKey` with
 * parameters; an old row without a key (written before 15.12) or a key not yet in the catalog — the fallback `message`.
 */
export function rolloverMessageText(
  view: Pick<ProjectRolloverView, 'message' | 'messageKey' | 'messageParams'>,
): string | null {
  if (view.messageKey === null || view.messageKey === undefined || view.messageKey === '' || !hasText(view.messageKey)) {
    return view.message ?? null;
  }
  return t(view.messageKey, view.messageParams ?? undefined);
}

/** Key of the system year rollover settings. */
export const projectRolloverDefaultsKey = ['project-rollover-defaults'] as const;

/**
 * `GET /api/v1/projects/{id}/rollover` — previous and next year, rollover state, proposed code, whether a draft
 * can be created (`Project.Manage` and the Manage grant on the project).
 */
export function fetchProjectRollover(projectId: number): Promise<ProjectRolloverView> {
  return apiFetch<ProjectRolloverView>(`/api/v1/projects/${String(projectId)}/rollover`);
}

/**
 * `POST /api/v1/projects/{id}/rollover` — create the next year project as a draft. `code` not passed — the code by
 * rule (the year in the code is replaced, otherwise the suffix `_YYYY`). A successor already exists, the code is taken, the project is not a single
 * calendar year — 409 (`rolloverSuccessorExists`, `rolloverCodeTaken`, `rolloverNotSingleYear`); a code not by rule —
 * 422 `rolloverCodeInvalid`.
 */
export function createNextYearProject(projectId: number, code?: string | null): Promise<ProjectRolloverView> {
  return apiFetch<ProjectRolloverView>(`/api/v1/projects/${String(projectId)}/rollover`, {
    method: 'POST',
    body: JSON.stringify({ code: code ?? null } satisfies Schemas['CreateNextYearProjectRequest']),
  });
}

export type ProjectRolloverSettingsView = Schemas['ProjectRolloverSettingsView'];

/**
 * ✎ stage 5b. `PUT /api/v1/projects/{id}/rollover/settings` — year rollover settings on a project: whether to create
 * the draft automatically and how many days before the year end. `null` — "as in the system". A number out of range — 422
 * `rolloverDaysOutOfRange`.
 */
export function saveProjectRolloverSettings(
  projectId: number,
  settings: { enabled: boolean | null; leadDays: number | null },
): Promise<ProjectRolloverView> {
  return apiFetch<ProjectRolloverView>(`/api/v1/projects/${String(projectId)}/rollover/settings`, {
    method: 'PUT',
    body: JSON.stringify(settings satisfies Schemas['SaveProjectRolloverSettingsRequest']),
  });
}

/**
 * `GET /api/v1/settings/project-rollover` — system rollover defaults: the job switch, N (days before the year end)
 * and K (days before 1 January for the reminder), with limits. The right is global `Project.Manage`.
 */
export function fetchProjectRolloverSettings(): Promise<ProjectRolloverSettingsView> {
  return apiFetch<ProjectRolloverSettingsView>('/api/v1/settings/project-rollover');
}

/** `PUT /api/v1/settings/project-rollover` — save the system year rollover defaults. */
export function saveProjectRolloverDefaults(
  settings: Schemas['SaveProjectRolloverDefaultsRequest'],
): Promise<ProjectRolloverSettingsView> {
  return apiFetch<ProjectRolloverSettingsView>('/api/v1/settings/project-rollover', {
    method: 'PUT',
    body: JSON.stringify(settings),
  });
}
