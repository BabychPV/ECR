import { apiFetch } from '@/api/client';
import { headerFieldBody, type HeaderFieldDefDto, type HeaderFieldDraft } from './headerField';

/**
 * Calls of the document header field editor — modelled on `columnApi.ts`
 * (`W5.2`). Unlike a column, there is no DELETE here at all: the server deliberately
 * does not declare it (the server session contract, `docs/build/02-contracts.md`
 * §9) — a header field cannot be removed from the administrator UI.
 */

/** The list of version header fields. The `Template.View` right. */
export function getHeaderFields(templateVersionId: number): Promise<HeaderFieldDefDto[]> {
  return apiFetch<HeaderFieldDefDto[]>(
    `/api/v1/template-versions/${String(templateVersionId)}/header-fields`,
  );
}

/**
 * Writes a header field; creates it if the code does not exist yet.
 *
 * ⚠ `PUT`, not `POST` — the same draft→publish contract as `saveColumn`
 * (`columnApi.ts`).
 */
export function saveHeaderField(
  templateVersionId: number,
  draft: HeaderFieldDraft,
): Promise<HeaderFieldDefDto> {
  return apiFetch<HeaderFieldDefDto>(
    `/api/v1/template-versions/${String(templateVersionId)}/header-fields/${encodeURIComponent(draft.code)}`,
    {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(headerFieldBody(draft)),
    },
  );
}
