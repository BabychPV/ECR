import type { components } from '@/api/schema';
import type { RegistryDefDto } from '@/api/types';
import type { CalcSubjectStream, PiStreamFromRoles } from '../piWizardApi';
import { hasRole, type WizardColumn } from './wizardModel';

/*
 * ✎ integ-pi-wizard-inline-create (людина 13.12: «хочу щоб в цьому вікні я все одразу зробив а не стрибати»): чиста модель
 * «+ New stream» і «+ New registry» на кроці 3 майстра. Нічого нового сервер не отримує — лише наявні
 * `POST /calc-subjects/streams`, `POST /registries` і `PUT /registries/{code}/definition`.
 */

type RegistryFieldSave = components['schemas']['RegistryFieldSaveDto'];

/** Шаблон коду ECR (`EcrCode.Pattern` на сервері): латинська літера, далі літери, цифри, `_`; до 64. */
export const EcrCodePattern = /^[A-Za-z][A-Za-z0-9_]{0,63}$/;

/** Код ECR з довільного тексту: лише `A-Za-z0-9_`, перша — літера (інакше префікс `F`), до 64. Порожній — `fallback`. */
export function codeOf(text: string, fallback = 'Code'): string {
  const cleaned = text.replace(/[^A-Za-z0-9_]+/g, '');
  const code = cleaned.length === 0 ? fallback : /^[A-Za-z]/.test(cleaned) ? cleaned : `F${cleaned}`;

  return code.slice(0, 64);
}

/** Форма «+ New stream». */
export interface NewStreamForm {
  readonly code: string;
  readonly name: string;
  readonly methodologyId: number | null;
}

/** Чого бракує формі (порожньо — можна «Create»). */
export function newStreamMissing(form: NewStreamForm): ('code' | 'name' | 'methodology')[] {
  const missing: ('code' | 'name' | 'methodology')[] = [];
  if (form.code.trim().length === 0) missing.push('code');
  if (form.name.trim().length === 0) missing.push('name');
  if (form.methodologyId === null) missing.push('methodology');

  return missing;
}

/**
 * Тіло нового потоку: код, назва, методологія — з форми; джерело, ID події, ключ, діапазон, дата, водяний знак, запит і
 * колонки `Input` — з ролей кроку 2 (`GET /sources/{id}/stream-config`, той самий розбір, що й «Add input from PI»).
 * Решта — як у порожнього потоку редактора: без проєктів, правил і розкладу.
 */
export function newStreamBody(roles: PiStreamFromRoles, form: NewStreamForm): CalcSubjectStream {
  // ⚠ Порожні поля — як `emptyStream()` редактора, але літералами: імпорт `calcSubjects/streamModel` виносив його окремим
  // чанком у статичний граф маршруту ExternalCalculationsPage (бюджет D-132).
  return {
    id: null,
    grain: 'Event',
    isActive: true,
    permitFormColumn: null,
    permitRules: [],
    permitTypeCode: null,
    projects: [],
    queryOverridden: false,
    rowMethodologies: [],
    scheduleCron: null,
    slots: [],
    unpackColumnPattern: null,
    unpackDropWithoutSeparator: false,
    unpackKeySlots: null,
    unpackKind: 'None',
    unpackSeparator: null,
    code: form.code.trim(),
    name: form.name.trim(),
    methodologyId: form.methodologyId,
    dataSourceId: roles.dataSourceId,
    sourceEntityId: roles.sourceEntityId,
    eventIdColumn: roles.eventIdColumn,
    keyColumns: [...roles.keyColumns],
    rangeColumn: roles.rangeColumn,
    dateColumn: roles.dateColumn,
    modifiedColumn: roles.modifiedColumn,
    query: roles.query,
    viewColumns: [...roles.viewColumns],
  };
}

/** Тип поля довідника за роллю колонки: Value — число, дати — дата, решта (Key, Dimension, Text) — рядок. */
export function registryDataTypeOf(column: Pick<WizardColumn, 'role'>): 'String' | 'Decimal' | 'Date' {
  switch (column.role) {
    case 'Value':
      return 'Decimal';
    case 'Start':
    case 'End':
    case 'ChangedAt':
      return 'Date';
    default:
      return 'String';
  }
}

/** Поле нового довідника і колонка кроку 2, з якої воно взялося. */
export interface PlannedField {
  readonly column: string;
  readonly field: RegistryFieldSave;
}

/**
 * Поля нового довідника з обраних колонок кроку 2: код — з назви ECR (унікальний), підпис — назва ECR. Колонка Key — ключове
 * поле (сервер не зберігає опис без ключового поля, `noKeyField`); жодне поле не обов'язкове — довідник наповнює синк.
 */
export function plannedRegistryFields(columns: readonly WizardColumn[]): PlannedField[] {
  const taken = new Set<string>();
  const unique = (base: string): string => {
    let code = base;
    for (let n = 2; taken.has(code.toUpperCase()); n += 1) code = `${base.slice(0, 60)}_${String(n)}`;
    taken.add(code.toUpperCase());

    return code;
  };

  return columns
    .filter((column) => column.selected)
    .map((column, index) => ({
      column: column.name,
      field: {
        id: null,
        code: unique(codeOf(column.ecrName.trim() || column.name, 'Field')),
        nameL10n: { values: { en: column.ecrName.trim() || column.name } },
        dataType: registryDataTypeOf(column),
        ordinal: index + 1,
        isRequired: false,
        isKey: hasRole(column, 'Key'),
        lookupRegistryDefId: null,
        unitId: null,
      },
    }));
}

/** Мапінг кроку 3 (колонка → поле) для щойно заведеного довідника: поле шукається за кодом. */
export function registryFieldsByColumn(
  registry: Pick<RegistryDefDto, 'fields'>,
  planned: readonly PlannedField[],
): Record<string, number | null> {
  const byCode = new Map(registry.fields.map((field) => [field.code.toUpperCase(), field.id]));

  return Object.fromEntries(planned.map((item) => [item.column, byCode.get(item.field.code.toUpperCase()) ?? null]));
}
