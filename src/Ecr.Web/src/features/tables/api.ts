import { apiFetch } from '@/api/client';
import type { TableRelationDto, TableRelationsDto } from '@/api/types';
import { relationBody, type RelationDraft } from './relation';

/**
 * Calls of the table relation editor (`ФВ-2.13`).
 *
 * ⛔ Relations are configured **on the web**, not in configs or code — and that is exactly why
 * this module exists. Until then the `TableRelationDef` mechanism had a table in the database,
 * an entity in the domain and no path by which a person could create a relation: it
 * would have appeared in the system only via a manual `INSERT`, exactly as
 * `ФВ-2.13` forbids.
 *
 * ⚠ Relations are read from the version, not from the template: they refer to
 * `TableDef`, and tables belong to a version. The version in the address also sets the edit
 * boundary — only a draft accepts it (`ФВ-7.1`).
 */

/**
 * Version relations together with the version state.
 *
 * ⛔ An envelope, not an array: an empty list is normal (the mechanism is optional), and exactly
 * then an array would say nothing about whether editing is allowed. The client would show
 * a «new relation» button on a published version, where the server would refuse
 * anyway.
 */
export function tableRelations(templateVersionId: number): Promise<TableRelationsDto> {
  return apiFetch<TableRelationsDto>(
    `/api/v1/template-versions/${String(templateVersionId)}/relations`,
  );
}

/**
 * Saves a relation; creates it if the code does not exist yet.
 *
 * ⚠ `PUT`, not `POST`: the relation's address is its **code**, and the caller sets it
 * (`D2-147`). So creation and change are one action, and a repeated request with the same
 * body gives the same state.
 *
 * ⚠ The code goes through `encodeURIComponent`: only Latin letters,
 * digits and underscore are allowed in it (`EcrCode`), but relying on that when building the address
 * would mean the first relaxed code check silently breaks routing.
 */
export function saveTableRelation(
  templateVersionId: number,
  draft: RelationDraft,
): Promise<TableRelationDto> {
  return apiFetch<TableRelationDto>(
    `/api/v1/template-versions/${String(templateVersionId)}/relations/${encodeURIComponent(draft.code)}`,
    {
      method: 'PUT',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(relationBody(draft)),
    },
  );
}

/** Removes a relation from the draft. */
export function deleteTableRelation(templateVersionId: number, code: string): Promise<void> {
  return apiFetch<void>(
    `/api/v1/template-versions/${String(templateVersionId)}/relations/${encodeURIComponent(code)}`,
    { method: 'DELETE' },
  );
}
