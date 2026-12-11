import { useQuery } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import type { components } from '@/api/schema';
import { queryKeys } from '@/api/queryKeys';
import { localized } from '@/shared/i18n/localized';
import { fetchAllPermitTypes } from '@/features/permits/types/useTypes';
import { typesKeys } from '@/features/permits/types/typesKeys';

type RegistryDefDto = components['schemas']['RegistryDefDto'];

/** Ціль приєднання для підказки: код, який піде в опис набору, і назва мовою користувача. */
export interface JoinTargetOption {
  readonly code: string;
  readonly name: string;
}

/** Тип дозволу з його таблицями. */
export interface JoinPermitTypeOption extends JoinTargetOption {
  readonly tables: readonly JoinTargetOption[];
}

/** Переліки цілей приєднання. Порожні, поки не завантажились або якщо користувач не має права їх читати. */
export interface JoinTargetLists {
  readonly permitTypes: readonly JoinPermitTypeOption[];
  readonly registries: readonly JoinTargetOption[];
}

/**
 * Переліки типів дозволів (з таблицями) і реєстрів — підказки до полів «код» у приєднанні (`PLAN.md` 14.6).
 *
 * ⚠ Це ПІДКАЗКИ, не обмеження: обидва переліки читаються з правом `Registry.View`, якого автор набору може не
 * мати, а вʼюхи `rpt.pt_*` будуються лише для опублікованих типів. Тому поле лишається вільним для вводу, а
 * помилка читання переліку не показується — чи існує ціль, каже рядок «вʼюху знайдено / не знайдено» під полем.
 * Ключі кешу ті самі, що в екранах типів дозволів і реєстрів: зайвого запиту не буде, якщо їх уже відкривали.
 */
export function useJoinTargetLists(enabled: boolean): JoinTargetLists {
  const types = useQuery({
    queryKey: typesKeys.list(),
    queryFn: fetchAllPermitTypes,
    enabled,
    retry: false,
  });
  const registries = useQuery({
    queryKey: queryKeys.registries.list(),
    queryFn: () => apiFetch<RegistryDefDto[]>('/api/v1/registries'),
    enabled,
    retry: false,
  });

  return {
    permitTypes: (types.data ?? []).map((item) => ({
      code: item.code,
      name: localized(item.nameL10n),
      tables: item.tables.map((table) => ({ code: table.code, name: localized(table.nameL10n) })),
    })),
    registries: (registries.data ?? []).map((item) => ({ code: item.code, name: localized(item.nameL10n) })),
  };
}

/** Кандидат ключа дозволу з опису джерела (`source-columns`): звідки дозвіл і код колонки чи поля. */
export interface PermitKeyCandidate {
  readonly source: 'Row' | 'Header';
  readonly code: string;
}

/**
 * Ключ приєднання дозволу за правилом застосунку (`PLAN.md` 14.8): колонка-довідник рядка, інакше поле шапки.
 *
 * Сервер віддає кандидатів уже в цьому порядку, тож береться перший. Ключ — супутник `<Код>_Id` (Id запису
 * реєстру): для шапки дозволу він дорівнює `_EntryId` вʼюхи `rpt.pt_<Тип>`, для таблиці дозволу — її `_PermitId`.
 * Для інших видів приєднання і без кандидатів — порожньо: ключ задає людина.
 */
export function permitJoinKeys(
  kind: string,
  candidates: readonly PermitKeyCandidate[] | null | undefined,
  headerAlias: string,
): { source: string; target: string; from: string | null }[] {
  const first = candidates?.[0];
  if (first === undefined || (kind !== 'PermitHeader' && kind !== 'PermitTable')) return [];
  return [
    {
      source: `${first.code}_Id`,
      target: kind === 'PermitHeader' ? '_EntryId' : '_PermitId',
      from: first.source === 'Header' ? headerAlias : null,
    },
  ];
}

/**
 * Ключ приєднання дозволу для джерела «Зовнішній розрахунок»: дозвіл рядка потоку — його колонка `_PermitId`
 * (шапки документа в потоку немає). Для інших видів приєднання ключ задає автор.
 */
export function calcPermitJoinKeys(kind: string): { source: string; target: string; from: string | null }[] {
  if (kind !== 'PermitHeader' && kind !== 'PermitTable') return [];
  return [{ source: '_PermitId', target: kind === 'PermitHeader' ? '_EntryId' : '_PermitId', from: null }];
}

/** Коди для підказки поля «код цілі» за видом приєднання. */
export function targetCodeOptions(lists: JoinTargetLists, kind: string): readonly JoinTargetOption[] {
  if (kind === 'PermitHeader' || kind === 'PermitTable') return lists.permitTypes;
  if (kind === 'Registry') return lists.registries;
  return [];
}

/** Таблиці вибраного типу дозволу; код типу звіряється без огляду на регістр, як на сервері. */
export function permitTableOptions(lists: JoinTargetLists, permitType: string): readonly JoinTargetOption[] {
  const wanted = permitType.trim().toLocaleLowerCase();
  return lists.permitTypes.find((item) => item.code.toLocaleLowerCase() === wanted)?.tables ?? [];
}
