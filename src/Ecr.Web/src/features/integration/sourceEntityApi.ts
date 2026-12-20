import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/** A collection entity in the response to creation or binding (`FR-13.11`). */
type SourceEntity = components['schemas']['SourceEntityDto'];
type CreateSourceEntityBody = components['schemas']['CreateSourceEntityRequest'];

/** Cache key of the entity list — the same as in the table and the schedule tab. */
export const SourceEntitiesQueryKey = ['sources'] as const;

/*
 * ⛔ Addresses are written out in full, not assembled from a helper — the same technique
 * as `scheduleApi.ts`: the guard `Кожна_дія_сервера_має_споживача_в_інтерфейсі`
 * looks for the literal `/api/v1/…` with the method next to it.
 *
 * Consumer — the Entities tab of the connection drawer (`SourceEntitiesTab.tsx`) and
 * the catalog form (`AddSourceEntityModal.tsx`).
 */

/**
 * Creates a collection entity from a source catalog item.
 *
 * ⚠ The code already exists in the connection — `409 ECR-INT-0409` (`sourceEntityDuplicate`),
 * not a second row.
 */
export function createSourceEntity(body: CreateSourceEntityBody): Promise<SourceEntity> {
  return apiFetch<SourceEntity>('/api/v1/sources', {
    method: 'POST',
    body: JSON.stringify(body),
  });
}

/**
 * Binds the entity to a reference; `null` — unbinds (`FR-8.11`).
 *
 * ⛔ Without the binding the server does not accept a mapping to a reference field
 * (`err.ECR-REQ-0422.entityFieldMapRegistryNotBound`).
 */
export function bindSourceEntityRegistry(id: number, registryDefId: number | null): Promise<SourceEntity> {
  return apiFetch<SourceEntity>(`/api/v1/sources/${id}/registry`, {
    method: 'PUT',
    body: JSON.stringify({ registryDefId }),
  });
}

/**
 * Sets the business key attribute of a collection entity; `null` — matching by PI ID (PI-FLOW-C2, AC-8).
 *
 * ⚠ Empty or longer than 128 characters — `422 ECR-REQ-0422` (`keyAttributeInvalid`).
 * Consumer — `KeyAttributeModal.tsx` from the Entities tab.
 */
export function setSourceEntityKeyAttribute(id: number, keyAttribute: string | null): Promise<SourceEntity> {
  return apiFetch<SourceEntity>(`/api/v1/sources/${id}/key-attribute`, {
    method: 'PUT',
    body: JSON.stringify({ keyAttribute }),
  });
}

/**
 * Enables (`true`) or disables (`false`) a single collection entity (fx-source-entity-active-toggle). A disabled one is collected neither by
 * the schedule nor by the button; repeating the same state — no change. Consumer — `SourceEntityActiveToggle.tsx`.
 */
export function setSourceEntityActive(id: number, isActive: boolean): Promise<SourceEntity> {
  return apiFetch<SourceEntity>(`/api/v1/sources/${id}/active`, {
    method: 'PUT',
    body: JSON.stringify({ isActive }),
  });
}

/** Read method and chosen columns with roles of a collection entity (PI wizard, step 3; integ-pi-source-wizard). */
export type SetSourceEntityColumnsBody = components['schemas']['SetSourceEntityColumnsRequest'];

/**
 * Replaces the read method and chosen columns of a collection entity entirely. Unchosen columns are not stored.
 *
 * ⚠ Exactly one `Key` (also the key attribute), no more than one `Start`/`End`/`ChangedAt`, events need `Start` —
 * otherwise `422 ECR-REQ-0422` (`sourceColumns*`); the query — SELECT only (`querySelectOnly`). Consumer — the PI wizard (lane 6).
 */
export function setSourceEntityColumns(id: number, body: SetSourceEntityColumnsBody): Promise<SourceEntity> {
  return apiFetch<SourceEntity>(`/api/v1/sources/${id}/columns`, {
    method: 'PUT',
    body: JSON.stringify(body),
  });
}

/** Report of reclassifying existing connection entities (`D-597`, AC-R). */
export type SourceEntityReclassifyReport = components['schemas']['SourceEntityReclassifyReport'];

/** ✎ all1217-pi-data-flow: report of reconciling AF element IDs (AF names are not unique — collection reads by ID). */
export type SourceElementIdReport = components['schemas']['SourceElementIdReport'];
export type SourceElementIdItem = components['schemas']['SourceElementIdItem'];

/** Reconcile connection element IDs: `apply=false` — report only. */
export function resolveSourceElementIds(dataSourceId: number, apply: boolean): Promise<SourceElementIdReport> {
  return apply
    ? apiFetch<SourceElementIdReport>(`/api/v1/data-sources/${dataSourceId}/entities/element-ids?apply=true`, { method: 'POST' })
    : apiFetch<SourceElementIdReport>(`/api/v1/data-sources/${dataSourceId}/entities/element-ids?apply=false`, { method: 'POST' });
}

/** Administrator's choice: the element ID among candidates of an ambiguous name. */
export function setSourceEntityElementId(sourceEntityId: number, elementId: string): Promise<SourceElementIdItem> {
  return apiFetch<SourceElementIdItem>(`/api/v1/sources/${sourceEntityId}/element-id`, {
    method: 'PUT',
    body: JSON.stringify({ elementId }),
  });
}

/**
 * Reclassifying existing collection entities to `D-597` kinds: `apply=false` — report only, `apply=true` — write;
 * `revert=true` — the reverse action (review #1092): all classified connection entities become "Element" again.
 *
 * ⛔ All addresses are full literals (the consumer guard looks for `/api/v1/…` with the method).
 */
export function reclassifySourceEntities(
  dataSourceId: number,
  apply: boolean,
  revert = false,
): Promise<SourceEntityReclassifyReport> {
  if (revert) {
    return apply
      ? apiFetch<SourceEntityReclassifyReport>(
          `/api/v1/data-sources/${dataSourceId}/entities/reclassify?apply=true&revert=true`,
          { method: 'POST' },
        )
      : apiFetch<SourceEntityReclassifyReport>(
          `/api/v1/data-sources/${dataSourceId}/entities/reclassify?apply=false&revert=true`,
          { method: 'POST' },
        );
  }
  return apply
    ? apiFetch<SourceEntityReclassifyReport>(`/api/v1/data-sources/${dataSourceId}/entities/reclassify?apply=true`, {
        method: 'POST',
      })
    : apiFetch<SourceEntityReclassifyReport>(`/api/v1/data-sources/${dataSourceId}/entities/reclassify?apply=false`, {
        method: 'POST',
      });
}
