import { apiFetch } from "@/api/client";
import type { components } from "@/api/schema";

type Schemas = components["schemas"];

/**
 * ✎ project-window (етап 6, §9): отримувачі сповіщень переходу року — перелік проєкту, системні типові і пошук
 * користувачів для вибору. Права перевіряє сервер.
 *
 * ⚠ Типи — прямо зі схеми: рукописних копій відповідей тут немає.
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
 * `GET /api/v1/projects/{id}/rollover/recipients` (`Project.Manage` і грант Manage) або, без `projectId`,
 * `GET /api/v1/settings/project-rollover/recipients` (глобальне `Project.Manage`) — перелік, хто отримає зараз і чи
 * налаштовано пошту.
 */
export function fetchRolloverRecipients(
  projectId?: number,
): Promise<ProjectRolloverRecipientsView> {
  return apiFetch<ProjectRolloverRecipientsView>(recipientsUrl(projectId));
}

/**
 * `PUT` тих самих адрес — перелік замінюється цілком; порожній — «як у системі». Рядок не «рівно користувач або роль»,
 * без каналу, невідомий отримувач, більше 100 — 422.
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

/** `GET /api/v1/users/search?q=` — пошук користувача за логіном, іменем або адресою (`Security.ManageUsers`). */
export function searchUsers(text: string): Promise<UserLookupView[]> {
  return apiFetch<UserLookupView[]>(
    `/api/v1/users/search?q=${encodeURIComponent(text)}`,
  );
}

/** Ключ кешу: перелік проєкту або системні типові (✎ project-general-ui: тут, щоб рядок налаштувань не тягнув редактор). */
export function rolloverRecipientsKey(projectId?: number): readonly unknown[] {
  return ["projectRollover", "recipients", projectId ?? "system"];
}
