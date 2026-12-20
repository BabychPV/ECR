import { apiFetch, EcrApiError } from '@/api/client';
import type { components } from '@/api/schema';
import type { CreateUnitRequest, UnitRef } from '@/api/types';

/** "Where used" — the single shape of `GET /…/{id}/usage` (directive no. 15, BE-15). */
export type UsageResponse = components['schemas']['UsageResponse'];
type UsageItem = components['schemas']['UsageItemDto'];

/** Refusal code "the unit is referenced". */
const UNIT_IN_USE = 'ECR-UOM-0409';

/*
 * ⛔ The URL is written out in full, not assembled from a helper — the same
 * technique as `features/registries/api.ts`: the guard
 * `Кожна_дія_сервера_має_споживача_в_інтерфейсі` looks in the client code
 * for the literal `/api/v1/…` together with the method next to it.
 */

/** Where a unit is used: the first 20 references and the total count. */
export function unitUsage(unitId: number): Promise<UsageResponse> {
  return apiFetch<UsageResponse>(`/api/v1/units/${unitId}/usage`);
}

/**
 * Deletes a unit. A unit with references gives `409 ECR-UOM-0409` — this is not
 * an accident but an answer on the merits, and the dialog shows it (see `unitReferences`).
 */
export function deleteUnit(unitId: number): Promise<void> {
  return apiFetch<void>(`/api/v1/units/${unitId}`, { method: 'DELETE' });
}

/**
 * Dependents from the `ECR-UOM-0409` refusal; `null` — a different refusal.
 *
 * ⛔ `null`, not an empty list: the server did not say "nobody references it".
 */
export function unitReferences(error: unknown): UsageResponse | null {
  if (!(error instanceof EcrApiError) || error.problem.errorCode !== UNIT_IN_USE) {
    return null;
  }

  const references = error.problem.extensions2?.['references'];
  if (!Array.isArray(references)) {
    return null;
  }

  // `total` comes as a string (a message catalog parameter); the list — the first 20.
  const total = Number(error.problem.extensions2?.['total']);

  return {
    total: Number.isFinite(total) ? total : references.length,
    items: references as UsageItem[],
  };
}

/** A unit for editing: with language dictionaries and the content version (BE-15). */
export type UnitDetail = components['schemas']['UnitDetail'];
type UpdateUnitBody = components['schemas']['UpdateUnitRequest'];

/** A unit for the edit form; right `Uom.EditCatalog`. */
export function getUnit(unitId: number): Promise<UnitDetail> {
  return apiFetch<UnitDetail>(`/api/v1/units/${unitId}`);
}

/**
 * Changes the symbol, name and — while nothing references the unit — the multiplier
 * and offset.
 *
 * ⛔ `If-Match` carries the `rowVersion` of the version that was SHOWN to the person (the same
 * contract as `updateDataSource`). Someone else's version — `409 unitChanged`.
 */
export function updateUnit(unitId: number, body: UpdateUnitBody, rowVersion: string): Promise<UnitDetail> {
  return apiFetch<UnitDetail>(`/api/v1/units/${unitId}`, {
    method: 'PUT',
    headers: { 'If-Match': `"${rowVersion}"` },
    body: JSON.stringify(body),
  });
}

/**
 * Creates a new derived unit (UI audit, lane 4).
 *
 * ⛔ Until then no account, including a fully privileged administrator, had
 * a way to add a unit of measure — the same class of defect that was already
 * fixed for lookups (`Q-200`).
 */
export function createUnit(body: CreateUnitRequest): Promise<UnitRef> {
  return apiFetch<UnitRef>('/api/v1/units', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(body),
  });
}
