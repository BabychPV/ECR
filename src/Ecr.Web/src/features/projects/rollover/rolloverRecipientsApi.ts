import { apiFetch } from "@/api/client";
import type { components } from "@/api/schema";

type Schemas = components["schemas"];

/**
 * ✎ project-window (stage 6, §9): year rollover notification recipients — the project list, system defaults and user
 * search for selection. Rights are checked by the server.
 *
 * ⚠ Types come straight from the schema: there are no handwritten copies of responses here.
 */
export type ProjectRolloverRecipientsView =
  Schemas["ProjectRolloverRecipientsView"];
export type ProjectRolloverRecipientView =
  Schemas["ProjectRolloverRecipientView"];
export type ProjectRolloverRecipientInput =
  Schemas["ProjectRolloverRecipientInput"];
export type UserLookupView = Schemas["UserLookupView"];

function recipientsUrl(projectId: number | undefined): string {
  return projectId === undefined
    ? "/api/v1/settings/project-rollover/recipients"
    : `/api/v1/projects/${String(projectId)}/rollover/recipients`;
}

/**
 * `GET /api/v1/projects/{id}/rollover/recipients` (`Project.Manage` and the Manage grant) or, without `projectId`,
 * `GET /api/v1/settings/project-rollover/recipients` (global `Project.Manage`) — the list, who will receive now and whether
 * mail is configured.
 */
export function fetchRolloverRecipients(
  projectId?: number,
): Promise<ProjectRolloverRecipientsView> {
  return apiFetch<ProjectRolloverRecipientsView>(recipientsUrl(projectId));
}

/**
 * `PUT` of the same addresses — the list is replaced entirely; an empty one — "as in the system". A row that is not "exactly a user or a role",
 * without a channel, an unknown recipient, more than 100 — 422.
 */
export function saveRolloverRecipients(
  projectId: number | undefined,
  recipients: ProjectRolloverRecipientInput[],
): Promise<ProjectRolloverRecipientsView> {
  return apiFetch<ProjectRolloverRecipientsView>(recipientsUrl(projectId), {
    method: "PUT",
    body: JSON.stringify({
      recipients,
    } satisfies Schemas["SaveProjectRolloverRecipientsRequest"]),
  });
}

/** How many people the search offers at once. */
export const UsersShown = 20;

/** `GET /api/v1/users/search?q=` — search a user by login, name or address (`Security.ManageUsers`).
 * One more than is shown is asked for: it proves that there are others. */
export function searchUsers(text: string): Promise<UserLookupView[]> {
  return apiFetch<UserLookupView[]>(
    `/api/v1/users/search?q=${encodeURIComponent(text)}&limit=${String(UsersShown + 1)}`,
  );
}

/** Cache key: the project list or system defaults (✎ project-general-ui: here, so the settings row does not pull in the editor). */
export function rolloverRecipientsKey(projectId?: number): readonly unknown[] {
  return ["projectRollover", "recipients", projectId ?? "system"];
}
