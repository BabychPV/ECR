import type { components } from '@/api/schema';
import type { RegistryDefDto } from '@/api/types';
import type { CalcSubjectStream, PiStreamFromRoles } from '../piWizardApi';
import { hasRole, type WizardColumn } from './wizardModel';

/*
 * ✎ integ-pi-wizard-inline-create (human 13.12: "I want to do everything in this window at once, not jump around"): the pure model of
 * "+ New stream" and "+ New registry" in step 3 of the wizard. The server receives nothing new — only the existing
 * `POST /calc-subjects/streams`, `POST /registries` and `PUT /registries/{code}/definition`.
 */

type RegistryFieldSave = components['schemas']['RegistryFieldSaveDto'];

/** ECR code pattern (`EcrCode.Pattern` on the server): a Latin letter, then letters, digits, `_`; up to 64. */
export const EcrCodePattern = /^[A-Za-z][A-Za-z0-9_]{0,63}$/;

/** An ECR code from arbitrary text: only `A-Za-z0-9_`, the first a letter (otherwise the prefix `F`), up to 64. Empty — `fallback`. */
export function codeOf(text: string, fallback = 'Code'): string {
  const cleaned = text.replace(/[^A-Za-z0-9_]+/g, '');
  const code = cleaned.length === 0 ? fallback : /^[A-Za-z]/.test(cleaned) ? cleaned : `F${cleaned}`;

  return code.slice(0, 64);
}

/** The "+ New stream" form. */
export interface NewStreamForm {
  readonly code: string;
  readonly name: string;
  readonly methodologyId: number | null;
}

/** What the form lacks (empty — "Create" is possible). */
export function newStreamMissing(form: NewStreamForm): ('code' | 'name' | 'methodology')[] {
  const missing: ('code' | 'name' | 'methodology')[] = [];
  if (form.code.trim().length === 0) missing.push('code');
  if (form.name.trim().length === 0) missing.push('name');
  if (form.methodologyId === null) missing.push('methodology');

  return missing;
}

/**
 * New stream body: code, name, methodology — from the form; source, event ID, key, range, date, watermark, query and
 * the `Input` columns — from the step 2 roles (`GET /sources/{id}/stream-config`, the same parsing as "Add input from PI").
 * The rest — as in an empty stream of the editor: without projects, rules and schedule.
 */
export function newStreamBody(roles: PiStreamFromRoles, form: NewStreamForm): CalcSubjectStream {
  // ⚠ Empty fields — like the editor's `emptyStream()`, but as literals: importing `calcSubjects/streamModel` pulled it out as a separate
  // chunk into the static graph of the ExternalCalculationsPage route (budget D-132).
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

/** Reference field type by column role: Value — number, dates — date, the rest (Key, Dimension, Text) — string. */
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

/** A field of the new reference and the step 2 column it came from. */
export interface PlannedField {
  readonly column: string;
  readonly field: RegistryFieldSave;
}

/**
 * Fields of the new reference from the chosen step 2 columns: code — from the ECR name (unique), label — the ECR name. The Key column is the key
 * field (the server does not store a description without a key field, `noKeyField`); no field is required — the reference is filled by sync.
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

/** Step 3 mapping (column → field) for a freshly created reference: the field is looked up by code. */
export function registryFieldsByColumn(
  registry: Pick<RegistryDefDto, 'fields'>,
  planned: readonly PlannedField[],
): Record<string, number | null> {
  const byCode = new Map(registry.fields.filter((field) => field.isRetired !== true).map((field) => [field.code.toUpperCase(), field.id]));

  return Object.fromEntries(planned.map((item) => [item.column, byCode.get(item.field.code.toUpperCase()) ?? null]));
}
