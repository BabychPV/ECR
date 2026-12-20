import { apiFetchResponse, EcrApiError } from "@/api/client";
import type { components } from "@/api/schema";

/**
 * Серверне збереження правил умовного форматування версії шаблону (ФВ-2.6/2.7,
 * `cfg.ConditionalFormatRule`). The rule model on the client — `conditionalFormat.ts`
 * (`ConditionalRule`); here only the transport, without React dependencies, so as not to
 * enlarge the `DocumentPage` bundle (the consumer is the lazy constructor editor).
 *
 * `PUT` replaces the whole set: the order in a column is the order in the list. A frozen
 * version answers `409 ECR-TMPL-0409`, an invalid rule — `422 ECR-CFG-0422`.
 *
 * ⛔ The set version: `GET` returns it in `ETag`, `PUT` carries it in `If-Match`
 * (the same contract as in the role grant, `GrantsPanel.tsx`). The set was changed
 * after reading — `409 ECR-TMPL-0409` with the current version in
 * `details.version` (`isStaleConditionalFormats`); without the header — `422`.
 */
export type ConditionalFormatRuleDto =
  components["schemas"]["ConditionalFormatRuleDto"];

/** The rule set together with the version from the `ETag` header. */
export interface ConditionalFormatSet {
  readonly rules: ConditionalFormatRuleDto[];
  readonly etag: string | null;
}

/** The version rules query key: the editor, the preview and saving read one cache. */
export const conditionalFormatsKey = (templateVersionId: number) =>
  ["conditionalFormats", templateVersionId] as const;

const url = (templateVersionId: number): string =>
  `/api/v1/template-versions/${String(templateVersionId)}/conditional-formats`;

/** The version rules. The `Template.View` right. */
export async function getConditionalFormats(
  templateVersionId: number,
): Promise<ConditionalFormatSet> {
  const response = await apiFetchResponse(url(templateVersionId));

  return {
    rules: (await response.json()) as ConditionalFormatRuleDto[],
    etag: response.headers.get("ETag"),
  };
}

/**
 * Replaces the rule set of a draft version. The `Template.Edit` right.
 *
 * @param etag The version from which THIS edit started (the read `ETag`), not
 *   the last server response: otherwise saving would silently erase someone else's edit
 *   the person did not see.
 */
export async function saveConditionalFormats(
  templateVersionId: number,
  rules: readonly ConditionalFormatRuleDto[],
  etag: string | null,
): Promise<ConditionalFormatSet> {
  const response = await apiFetchResponse(url(templateVersionId), {
    method: "PUT",
    headers: {
      "Content-Type": "application/json",
      ...(etag === null ? {} : { "If-Match": etag }),
    },
    body: JSON.stringify({ rules }),
  });

  return {
    rules: (await response.json()) as ConditionalFormatRuleDto[],
    etag: response.headers.get("ETag"),
  };
}

/**
 * Whether this is a refusal because of a stale set version (`ECR-TMPL-0409` with the current
 * version in `details.version`), not a frozen version of the template with the same code.
 */
export function isStaleConditionalFormats(error: unknown): boolean {
  return (
    error instanceof EcrApiError &&
    error.problem.status === 409 &&
    error.problem.errorCode === "ECR-TMPL-0409" &&
    typeof error.problem.extensions2?.["version"] === "string"
  );
}
