import { apiFetch } from '@/api/client';
import type { RenameTemplateRequest, SetTemplateDocumentPolicyRequest, TemplateCard } from '@/api/types';

/**
 * The template card: reading, renaming, archiving (directive №15,
 * `BE-26`).
 *
 * ⚠ There is no template code in any action here: it is the business key by which projects
 * refer to the template, and it cannot be changed (`templates.codeHint`).
 *
 * ⛔ The dependants counter comes in THE SAME response as the card
 * (`TemplateCard.dependents`), and there is deliberately no separate request for it: the archiving
 * screen must not show the button before the number for the sake of which it is
 * pressed.
 */

/** The template card together with the dependants counter. */
export function fetchTemplateCard(templateId: number): Promise<TemplateCard> {
  return apiFetch<TemplateCard>(`/api/v1/templates/${String(templateId)}`);
}

/** Changes the template name; returns the updated card. */
export function renameTemplate(
  templateId: number,
  nameL10n: Record<string, string>,
): Promise<TemplateCard> {
  return apiFetch<TemplateCard>(`/api/v1/templates/${String(templateId)}`, {
    method: 'PUT',
    body: JSON.stringify({ nameL10n } satisfies RenameTemplateRequest),
  });
}

/**
 * Archives a template: it is no longer offered for new documents.
 *
 * ⚠ Existing documents keep working — the archive does not stop filling in already created
 * forms. The server rejects a repeated archiving with `409 ECR-TMPL-0409`.
 */
export function archiveTemplate(templateId: number): Promise<TemplateCard> {
  return apiFetch<TemplateCard>(`/api/v1/templates/${String(templateId)}/archive`, {
    method: 'POST',
  });
}

/** Returns an archived template into circulation. */
export function restoreTemplate(templateId: number): Promise<TemplateCard> {
  return apiFetch<TemplateCard>(`/api/v1/templates/${String(templateId)}/restore`, {
    method: 'POST',
  });
}

/**
 * ✎ P-1129-ACCESS (AC-7): the template document limit per project (`null` — no limit); returns the updated card.
 *
 * ⚠ A limit lower than the existing number of documents in some project is rejected by the server with `409 ECR-TMPL-0409`
 * (`documentLimitBelowExisting`, for 1 — `singleDocumentDuplicates`) and changes nothing.
 */
export function setTemplateDocumentLimit(templateId: number, maxDocumentsPerProject: number | null): Promise<TemplateCard> {
  return apiFetch<TemplateCard>(`/api/v1/templates/${String(templateId)}/document-policy`, {
    method: 'PUT',
    body: JSON.stringify({ maxDocumentsPerProject } satisfies SetTemplateDocumentPolicyRequest),
  });
}

/**
 * ✎ b14 (D-579): "editing window = project year + offset" for annual template data (`true`) or the period
 * state (`false`). The document limit is passed as the current one — the same endpoint, without changing the limit.
 */
export function setTemplateYearEditWindow(card: TemplateCard, yearEditWindow: boolean): Promise<TemplateCard> {
  return apiFetch<TemplateCard>(`/api/v1/templates/${String(card.id)}/document-policy`, {
    method: 'PUT',
    body: JSON.stringify({
      maxDocumentsPerProject: card.maxDocumentsPerProject ?? null,
      yearEditWindow,
    } satisfies SetTemplateDocumentPolicyRequest),
  });
}

/**
 * How much work archiving will touch in total — one number for the warning.
 *
 * ⚠ Versions are NOT in the sum: they belong to the template itself, while the question before
 * archiving is "how much of someone else's depends on it".
 */
export function dependentWorkCount(card: TemplateCard): number {
  return card.dependents.projects + card.dependents.documents;
}
