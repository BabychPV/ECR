import type { components } from '@/api/schema';
import type {
  CreateSourceEventMapRequest,
  SourceEventFieldInput,
  SourceEventMap,
  UpdateSourceEventMapRequest,
} from './sourceEventsApi';

/**
 * Event mapping form model (HSE301 A6, FEATURE-HSE301-VIEW §4.7.3, §10.6): pure logic without UI:
 * form state, pre-submit checks and building the `POST`/`PUT` body.
 *
 * ⛔ The checks here are a hint BEFORE submit, not a replacement for the server's: the server stays final
 * (`err.ECR-INT-0422.eventMapStartEndRequired`, `.eventMapValueKindMismatch` …), the form only prevents pressing
 * "Save" when the refusal is known in advance.
 */

export type AttributeScope = components['schemas']['SourceEventAttributeScope'];
export type ValueKind = components['schemas']['SourceEventValueKind'];
export type VolumeMode = components['schemas']['SourceEventVolumeMode'];

/** Reserved attributes: the event's own time and name (§4.7.3). */
export const StartAttribute = '$start';
export const EndAttribute = '$end';
export const NameAttribute = '$name';
export const ReservedAttributes = [StartAttribute, EndAttribute, NameAttribute] as const;

export const VolumeModes = ['None', 'EventAttribute', 'RowWindow'] as const satisfies readonly VolumeMode[];
export const ValueKinds = ['Direct', 'LookupByCode', 'LookupByName', 'ValueMap'] as const satisfies readonly ValueKind[];

/** Dynamic table column: only what the form reads from `ColumnDto`. */
export interface MapColumn {
  readonly id: number;
  readonly code: string;
  readonly header: string;
  readonly dataType: string;
  readonly lookupRegistryDefId: number | null;
  readonly unitId: number | null;
}

/** Pair "PI value → reference record"; `registryEntryId = null` means not yet chosen. */
export interface ValuePair {
  readonly sourceValue: string;
  readonly registryEntryId: number | null;
}

/** Grid row "column ↔ attribute". `key` is for React only and does not go to the server. */
export interface FieldRow {
  readonly key: string;
  readonly targetColumnDefId: number | null;
  readonly sourceAttribute: string;
  readonly attributeScope: AttributeScope;
  readonly valueKind: ValueKind;
  readonly sourceUnitId: number | null;
  readonly targetUnitId: number | null;
  readonly values: readonly ValuePair[];
}

export interface MapFormState {
  readonly documentId: number | null;
  readonly tableDefId: number | null;
  readonly volumeMode: VolumeMode;
  readonly filterAttribute: string;
  readonly filterScope: AttributeScope | null;
  readonly filterValue: string;
  readonly isActive: boolean;
  readonly fields: readonly FieldRow[];
  /**
   * Mapping version from which the form was opened (AN-40 / L9-06); `null` means a new mapping. Returned in `PUT`: an edit or
   * pause from a stale state gives `409`, rather than silently rolling back someone else's field change.
   */
  readonly rowVersion: string | null;
}

let rowSeed = 0;

/** New empty grid row. */
export function newFieldRow(patch: Partial<Omit<FieldRow, 'key'>> = {}): FieldRow {
  rowSeed += 1;

  return {
    key: `f${String(rowSeed)}`,
    targetColumnDefId: null,
    sourceAttribute: '',
    attributeScope: 'Event',
    valueKind: 'Direct',
    sourceUnitId: null,
    targetUnitId: null,
    values: [],
    ...patch,
  };
}

/**
 * State of a new mapping: `$start` and `$end` are already rows (without a column): they are required, and the person only
 * chooses where they go.
 */
export function emptyForm(): MapFormState {
  return {
    documentId: null,
    tableDefId: null,
    volumeMode: 'None',
    filterAttribute: '',
    filterScope: null,
    filterValue: '',
    isActive: true,
    fields: [newFieldRow({ sourceAttribute: StartAttribute }), newFieldRow({ sourceAttribute: EndAttribute })],
    rowVersion: null,
  };
}

/** Form state from a mapping that already exists on the server. */
export function formFromMap(map: SourceEventMap): MapFormState {
  return {
    documentId: map.documentId,
    tableDefId: map.tableDefId,
    volumeMode: map.volumeMode,
    filterAttribute: map.filterAttribute ?? '',
    filterScope: map.filterScope,
    filterValue: map.filterValue ?? '',
    isActive: map.isActive,
    rowVersion: map.rowVersion,
    fields: map.fields.map((field) =>
      newFieldRow({
        targetColumnDefId: field.targetColumnDefId,
        sourceAttribute: field.sourceAttribute,
        attributeScope: field.attributeScope,
        valueKind: field.valueKind,
        sourceUnitId: field.sourceUnitId,
        targetUnitId: field.targetUnitId,
        values: field.values.map((value) => ({
          sourceValue: value.sourceValue,
          registryEntryId: value.registryEntryId,
        })),
      }),
    ),
  };
}

/** Whether the attribute is reserved (`$start`/`$end`/`$name`): its scope is always `Event`. */
export function isReserved(attribute: string): boolean {
  return (ReservedAttributes as readonly string[]).includes(attribute);
}

/** Whether the column is a reference: lookup by code, name and the correspondence table make sense only for it. */
export function isLookupColumn(column: MapColumn | undefined): boolean {
  return column?.dataType === 'Lookup';
}

/** Whether the column is a date (target of `$start`/`$end`). */
export function isDateColumn(column: MapColumn | undefined): boolean {
  return column?.dataType === 'Date';
}

/** Whether the column is numeric: units are shown only for it. */
export function isNumericColumn(column: MapColumn | undefined): boolean {
  return column?.dataType === 'Decimal' || column?.dataType === 'Int';
}

/** Which value write methods make sense to offer for the column. */
export function valueKindsFor(column: MapColumn | undefined): readonly ValueKind[] {
  return isLookupColumn(column) ? ValueKinds : ['Direct'];
}

/** Why the form cannot be saved; empty means it can. */
export type MapFormProblem =
  | 'documentRequired'
  | 'tableRequired'
  | 'startEndRequired'
  | 'startEndNotDate'
  | 'fieldIncomplete'
  | 'duplicateColumn'
  | 'valueKindMismatch'
  | 'valueMapIncomplete'
  | 'filterIncomplete';

/**
 * Pre-submit form validation: the same rules as in the handler (§4.7.3):
 * required `$start`/`$end` on Date columns, narrowing as three values together or none, Lookup
 * methods only on a Lookup column, the correspondence table without empty pairs.
 */
export function validateForm(state: MapFormState, columns: readonly MapColumn[]): MapFormProblem[] {
  const problems: MapFormProblem[] = [];
  const byId = new Map(columns.map((column) => [column.id, column]));

  if (state.documentId === null) problems.push('documentRequired');
  if (state.tableDefId === null) problems.push('tableRequired');

  const start = state.fields.find((field) => field.sourceAttribute === StartAttribute);
  const end = state.fields.find((field) => field.sourceAttribute === EndAttribute);

  if (start?.targetColumnDefId == null || end?.targetColumnDefId == null) {
    problems.push('startEndRequired');
  } else if (
    !isDateColumn(byId.get(start.targetColumnDefId)) ||
    !isDateColumn(byId.get(end.targetColumnDefId))
  ) {
    problems.push('startEndNotDate');
  }

  if (state.fields.some((field) => field.targetColumnDefId === null || field.sourceAttribute.trim().length === 0)) {
    problems.push('fieldIncomplete');
  }

  const targets = state.fields.flatMap((field) => (field.targetColumnDefId === null ? [] : [field.targetColumnDefId]));
  if (new Set(targets).size !== targets.length) problems.push('duplicateColumn');

  if (
    state.fields.some(
      (field) =>
        field.valueKind !== 'Direct' &&
        field.targetColumnDefId !== null &&
        columns.length > 0 &&
        !isLookupColumn(byId.get(field.targetColumnDefId)),
    )
  ) {
    problems.push('valueKindMismatch');
  }

  if (
    state.fields.some(
      (field) =>
        field.valueKind === 'ValueMap' &&
        (field.values.length === 0 ||
          field.values.some((pair) => pair.sourceValue.trim().length === 0 || pair.registryEntryId === null)),
    )
  ) {
    problems.push('valueMapIncomplete');
  }

  const filterParts = [state.filterAttribute.trim().length > 0, state.filterScope !== null, state.filterValue.trim().length > 0];
  if (filterParts.some(Boolean) && !filterParts.every(Boolean)) problems.push('filterIncomplete');

  return problems;
}

function fieldInput(field: FieldRow): SourceEventFieldInput {
  return {
    targetColumnDefId: field.targetColumnDefId ?? 0,
    sourceAttribute: field.sourceAttribute.trim(),
    attributeScope: isReserved(field.sourceAttribute) ? 'Event' : field.attributeScope,
    valueKind: field.valueKind,
    sourceUnitId: field.sourceUnitId,
    targetUnitId: field.targetUnitId,
    values:
      field.valueKind === 'ValueMap'
        ? field.values.map((pair) => ({ sourceValue: pair.sourceValue.trim(), registryEntryId: pair.registryEntryId ?? 0 }))
        : null,
  };
}

/** Narrowing: three values together or three `null`; the server accepts no half-way. */
function filterOf(state: MapFormState): Pick<CreateSourceEventMapRequest, 'filterAttribute' | 'filterScope' | 'filterValue'> {
  const attribute = state.filterAttribute.trim();
  const value = state.filterValue.trim();

  return attribute.length > 0 && value.length > 0 && state.filterScope !== null
    ? { filterAttribute: attribute, filterScope: state.filterScope, filterValue: value }
    : { filterAttribute: null, filterScope: null, filterValue: null };
}

/** `POST /source-event-maps` body. Called only for a form without problems (`validateForm`). */
export function toCreateRequest(sourceEntityId: number, state: MapFormState): CreateSourceEventMapRequest {
  return {
    sourceEntityId,
    documentId: state.documentId ?? 0,
    tableDefId: state.tableDefId ?? 0,
    volumeMode: state.volumeMode,
    ...filterOf(state),
    fields: state.fields.map(fieldInput),
  };
}

/** `PUT /source-event-maps/{id}` body: full replacement, `isActive: false` is a pause. */
export function toUpdateRequest(state: MapFormState): UpdateSourceEventMapRequest {
  return {
    volumeMode: state.volumeMode,
    isActive: state.isActive,
    ...filterOf(state),
    fields: state.fields.map(fieldInput),
    rowVersion: state.rowVersion,
  };
}

/** Pause/resume body: the same mapping without any change except `isActive`. */
export function toggleActiveRequest(map: SourceEventMap): UpdateSourceEventMapRequest {
  return toUpdateRequest({ ...formFromMap(map), isActive: !map.isActive });
}
