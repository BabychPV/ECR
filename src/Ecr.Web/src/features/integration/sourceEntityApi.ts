import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';

/** Сутність збору у відповіді на заведення чи прив'язку (`ФВ-13.11`). */
type SourceEntity = components['schemas']['SourceEntityDto'];
type CreateSourceEntityBody = components['schemas']['CreateSourceEntityRequest'];

/** Ключ кешу переліку сутностей — той самий, що в таблиці й вкладці розкладу. */
export const SourceEntitiesQueryKey = ['sources'] as const;

/*
 * ⛔ Адреси записані повністю, а не збираються з помічника — той самий прийом,
 * що й `scheduleApi.ts`: сторож `Кожна_дія_сервера_має_споживача_в_інтерфейсі`
 * шукає літерал `/api/v1/…` разом із методом поруч.
 *
 * Споживач — вкладка Entities шухляди з'єднання (`SourceEntitiesTab.tsx`) і
 * форма з каталогу (`AddSourceEntityModal.tsx`).
 */

/**
 * Заводить сутність збору з позиції каталогу джерела.
 *
 * ⚠ Код уже є в з'єднанні — `409 ECR-INT-0409` (`sourceEntityDuplicate`),
 * а не другий рядок.
 */
export function createSourceEntity(body: CreateSourceEntityBody): Promise<SourceEntity> {
  return apiFetch<SourceEntity>('/api/v1/sources', {
    method: 'POST',
    body: JSON.stringify(body),
  });
}

/**
 * Прив'язує сутність до довідника; `null` — відв'язує (`ФВ-8.11`).
 *
 * ⛔ Без прив'язки мапінг на поле довідника сервер не приймає
 * (`err.ECR-REQ-0422.entityFieldMapRegistryNotBound`).
 */
export function bindSourceEntityRegistry(id: number, registryDefId: number | null): Promise<SourceEntity> {
  return apiFetch<SourceEntity>(`/api/v1/sources/${id}/registry`, {
    method: 'PUT',
    body: JSON.stringify({ registryDefId }),
  });
}

/**
 * Задає атрибут бізнес-ключа сутності збору; `null` — зіставлення за ID PI (PI-FLOW-C2, AC-8).
 *
 * ⚠ Порожній чи довший за 128 символів — `422 ECR-REQ-0422` (`keyAttributeInvalid`).
 * Споживач — `KeyAttributeModal.tsx` з вкладки Entities.
 */
export function setSourceEntityKeyAttribute(id: number, keyAttribute: string | null): Promise<SourceEntity> {
  return apiFetch<SourceEntity>(`/api/v1/sources/${id}/key-attribute`, {
    method: 'PUT',
    body: JSON.stringify({ keyAttribute }),
  });
}

/**
 * Вмикає (`true`) або вимикає (`false`) окрему сутність збору (fx-source-entity-active-toggle). Вимкнена не збирається ні
 * розкладом, ні кнопкою; повтор того самого стану — без змін. Споживач — `SourceEntityActiveToggle.tsx`.
 */
export function setSourceEntityActive(id: number, isActive: boolean): Promise<SourceEntity> {
  return apiFetch<SourceEntity>(`/api/v1/sources/${id}/active`, {
    method: 'PUT',
    body: JSON.stringify({ isActive }),
  });
}

/** Спосіб читання й обрані колонки з ролями сутності збору (майстер PI, крок 3; integ-pi-source-wizard). */
export type SetSourceEntityColumnsBody = components['schemas']['SetSourceEntityColumnsRequest'];

/**
 * Замінює спосіб читання й обрані колонки сутності збору цілком. Не обрані колонки не зберігаються.
 *
 * ⚠ Рівно одна `Key` (вона ж — атрибут ключа), не більше однієї `Start`/`End`/`ChangedAt`, подіям потрібен `Start` —
 * інакше `422 ECR-REQ-0422` (`sourceColumns*`); запит — лише SELECT (`querySelectOnly`). Споживач — майстер PI (lane 6).
 */
export function setSourceEntityColumns(id: number, body: SetSourceEntityColumnsBody): Promise<SourceEntity> {
  return apiFetch<SourceEntity>(`/api/v1/sources/${id}/columns`, {
    method: 'PUT',
    body: JSON.stringify(body),
  });
}

/** Звіт перекласифікації наявних сутностей з'єднання (`D-597`, AC-R). */
export type SourceEntityReclassifyReport = components['schemas']['SourceEntityReclassifyReport'];

/** ✎ all1217-pi-data-flow: звіт звірки ID елементів AF (імена AF не унікальні — збір читає за ID). */
export type SourceElementIdReport = components['schemas']['SourceElementIdReport'];
export type SourceElementIdItem = components['schemas']['SourceElementIdItem'];

/** Звірка ID елементів з'єднання: `apply=false` — лише звіт. */
export function resolveSourceElementIds(dataSourceId: number, apply: boolean): Promise<SourceElementIdReport> {
  return apply
    ? apiFetch<SourceElementIdReport>(`/api/v1/data-sources/${dataSourceId}/entities/element-ids?apply=true`, { method: 'POST' })
    : apiFetch<SourceElementIdReport>(`/api/v1/data-sources/${dataSourceId}/entities/element-ids?apply=false`, { method: 'POST' });
}

/** Вибір адміністратора: ID елемента з кандидатів неоднозначного імені. */
export function setSourceEntityElementId(sourceEntityId: number, elementId: string): Promise<SourceElementIdItem> {
  return apiFetch<SourceElementIdItem>(`/api/v1/sources/${sourceEntityId}/element-id`, {
    method: 'PUT',
    body: JSON.stringify({ elementId }),
  });
}

/**
 * Перекласифікація наявних сутностей збору на види `D-597`: `apply=false` — лише звіт, `apply=true` — запис;
 * `revert=true` — зворотна дія (огляд #1092): усі класифіковані сутності з'єднання знову «Елемент».
 *
 * ⛔ Усі адреси — повними літералами (сторож споживачів шукає `/api/v1/…` разом з методом).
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
