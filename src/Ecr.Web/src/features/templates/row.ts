import type { components } from '@/api/schema';
import type { TableDto } from '@/api/types';
import type { LocalizedValue } from '@/shared/ui/LocalizedInput';

/**
 * The draft of a fixed table row in the editor (`W5.2`, the third vertical
 * slice of template structure authoring — modelled on `sheet.ts` (`FR-2.1`, `W5.0`)
 * and `column.ts`).
 */

/** Aliases of generated types (`D-137`) — see the comment in `column.ts`. */
type Schemas = components['schemas'];

/**
 * A row in the version STRUCTURE (`GET …/structure`) that describes an existing row
 * for the list in `TemplateVersionPage`.
 *
 * ⛔ Index access to the already generated `TableDto['rows']`, not a separate
 * alias via `Schemas['TemplateRowDto']`: `src/api/types.ts` is not in the SCOPE
 * of this slice, and the type itself already exists in the schema (the version structure with rows
 * has been read by `GET …/structure` since `GetTemplateStructureHandler` appeared).
 */
type TemplateRowDto = TableDto['rows'][number];

/** The row role — mirrors `Ecr.Domain.Enums.RowKind`. */
type RowKind = Schemas['RowKind'];

export const RowKindOptions: readonly RowKind[] = ['Group', 'Item', 'Balance', 'Note', 'Header'];

/** The row in the response of `PUT …/tables/{tableId}/rows/{code}`. */
export type RowDefDto = Schemas['RowDefDto'];

/** Body of the request `PUT …/tables/{tableId}/rows/{code}`. */
type SaveRowDefRequest = Schemas['SaveRowDefRequest'];

/**
 * The row draft in the editor.
 *
 * ⚠ `TemplateRowDto.label` is a RESOLVED label in ONE language
 * (`GetTemplateStructureHandler.Row`: `row.LabelL10n.Get("en")`), not the full
 * `LabelL10n` in all catalog languages — unlike `SheetDto.nameL10n`.
 * So the draft of a row that was not yet saved through this editor in THIS SESSION
 * is built by `rowDraftOf` WITH ONE language — and marks `hasFullLabel:
 * false`, so that the form warns: saving without editing the other languages will erase them
 * (`PUT` is a full replacement, `D2-147`; the route has no partial patch). The same
 * trade-off as `hasFullData` in `ColumnDraft`.
 */
export interface RowDraft {
  readonly rowKey: string;
  readonly labelL10n: LocalizedValue;
  readonly ordinal: number | null;
  readonly rowKind: RowKind;
  readonly parentRowKey: string;
  readonly isReadOnly: boolean;
  readonly isNew: boolean;

  /** Formulas fill the row; only such a row has a formula target. */
  readonly isCalculated: boolean;

  /** Short name by which the formulas fill the row; publishing refuses a new calculated row without its own. */
  readonly calculationTarget: string;

  /** The month the row belongs to in a year table that holds its months in rows; `null` - as the row above, or every month. */
  readonly monthNumber: number | null;

  /** The unit of the numbers of the row, for its cells in columns without a unit; `null` - none. */
  readonly unitId: number | null;

  /** `false` — `labelL10n` here only in the interface language, not all (see the type comment). */
  readonly hasFullLabel: boolean;
}

/** An empty draft of a new row. */
export function emptyRowDraft(nextOrdinal: number): RowDraft {
  return {
    rowKey: '',
    labelL10n: {},
    ordinal: nextOrdinal,
    rowKind: 'Item',
    parentRowKey: '',
    isReadOnly: false,
    isNew: true,
    isCalculated: false,
    calculationTarget: '',
    monthNumber: null,
    unitId: null,
    hasFullLabel: true,
  };
}

/**
 * A draft from an existing row — for editing.
 *
 * @param row The row description from the version structure.
 * @param full The full response of this PUT from THIS session, if the row has already been
 * saved through this editor since the page was opened.
 */
export function rowDraftOf(row: TemplateRowDto, full?: RowDefDto): RowDraft {
  if (full !== undefined) {
    return {
      rowKey: full.rowKey,
      labelL10n: { ...(full.labelL10n.values ?? {}) },
      ordinal: full.ordinal,
      rowKind: full.rowKind,
      parentRowKey: full.parentRowKey ?? '',
      isReadOnly: full.isReadOnly,
      isNew: false,
      isCalculated: isCalculated(full.calculationRole),
      calculationTarget: full.calculationTarget ?? '',
      monthNumber: full.monthNumber ?? null,
      unitId: full.unitId ?? null,
      hasFullLabel: true,
    };
  }

  return {
    rowKey: row.rowKey,
    labelL10n: row.label === null || row.label.length === 0 ? {} : { en: row.label },
    ordinal: row.ordinal,
    rowKind: row.rowKind as RowKind,
    parentRowKey: row.parentRowKey ?? '',
    isReadOnly: row.isReadOnly,
    isNew: false,
    isCalculated: isCalculated(row.calculationRole),
    calculationTarget: row.calculationTarget ?? '',
    monthNumber: row.monthNumber ?? null,
    unitId: row.unitId ?? null,
    hasFullLabel: false,
  };
}

function isCalculated(role: Schemas['RowCalculationRole'] | undefined): boolean {
  return role !== undefined && role !== null && role !== 'None';
}

/** What exactly prevents saving the draft. */
export type RowBlocker = 'RowKey' | 'Label';

/** Why the draft cannot be saved yet; `null` — it can. */
export function whyCannotSaveRow(draft: RowDraft): RowBlocker | null {
  if (draft.rowKey.trim().length === 0) return 'RowKey';
  if (!/^[A-Za-z0-9_.-]{1,100}$/.test(draft.rowKey)) return 'RowKey';

  if (Object.values(draft.labelL10n).every((text) => text.trim().length === 0)) return 'Label';

  return null;
}

/** Body of the request `PUT …/tables/{tableId}/rows/{code}`. */
export function rowBody(draft: RowDraft): SaveRowDefRequest {
  return {
    labelL10n: draft.labelL10n,
    ordinal: draft.ordinal,
    rowKind: draft.rowKind,
    parentRowKey: draft.parentRowKey.trim().length === 0 ? null : draft.parentRowKey.trim(),
    isReadOnly: draft.isReadOnly,
    // An absent field keeps the stored value, an empty text removes it.
    ...(draft.isCalculated ? { calculationTarget: draft.calculationTarget.trim() } : {}),
    // Zero removes the month, an absent field would keep it.
    monthNumber: draft.monthNumber ?? 0,
    // The same for the unit.
    unitId: draft.unitId ?? 0,
  };
}
