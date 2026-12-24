import type { components } from '@/api/schema';
import type { LocalizedValue } from '@/shared/ui/LocalizedInput';
import { type CellDataType } from './column';

/**
 * The draft of a document header field of a template version (the same draft→publish
 * contract as `ColumnDef`/`column.ts`, W5.2) — the level of the whole document, not
 * of a table: `Template.View` reads, `Template.Edit` writes
 * `PUT …/header-fields/{code}`.
 *
 * ⚠ Unlike the column (`ColumnDraft`, `Q-012`): `GET …/header-fields`
 * returns the same full `HeaderFieldDefDto` that `PUT` accepts and returns
 * — i.e. there is no "poor structure versus full PUT" difference, and the draft needs
 * neither `hasFullData` nor a session cache (`savedColumns` in
 * `TemplateVersionPage.tsx`). Nor are there the extended column fields (style,
 * precision/scale, display format, unit, default value) —
 * a document header does not carry them (`HeaderFieldDef.cs`).
 */

type Schemas = components['schemas'];

/** The header field in the response of `GET …/header-fields` and `PUT …/header-fields/{code}`. */
export type HeaderFieldDefDto = Schemas['HeaderFieldDefDto'];

/** Body of the request `PUT …/header-fields/{code}`. */
type SaveHeaderFieldDefRequest = Schemas['SaveHeaderFieldDefRequest'];

export interface HeaderFieldDraft {
  readonly code: string;
  readonly labelL10n: LocalizedValue;
  readonly ordinal: number | null;
  readonly dataType: CellDataType;
  readonly isRequired: boolean;

  /**
   * The registry for the `Lookup` type; for other types always `null` —
   * `headerFieldBody` below does not send it, even if the form managed to
   * keep a stale value after the type switch (`HeaderFieldDef.SetLookup`
   * on the server would reject it with `ECR-TMPL-0422` anyway).
   */
  readonly lookupRegistryDefId: number | null;

  /** What the field means for the application ('' - an ordinary field). */
  readonly systemRole: string;

  readonly isNew: boolean;
}

/** An empty draft of a new header field. */
export function emptyHeaderFieldDraft(nextOrdinal: number | null): HeaderFieldDraft {
  return {
    code: '',
    labelL10n: {},
    ordinal: nextOrdinal,
    dataType: 'String',
    isRequired: false,
    lookupRegistryDefId: null,
    systemRole: '',
    isNew: true,
  };
}

/** A draft from an existing header field — for editing. */
export function headerFieldDraftOf(field: HeaderFieldDefDto): HeaderFieldDraft {
  return {
    code: field.code,
    labelL10n: { ...(field.labelL10n.values ?? {}) },
    ordinal: field.ordinal,
    dataType: field.dataType,
    isRequired: field.isRequired,
    lookupRegistryDefId: field.lookupRegistryDefId,
    systemRole: field.systemRole ?? '',
    isNew: false,
  };
}

/**
 * What exactly prevents saving the draft.
 *
 * ⚠ `LookupRequired`, not a silent sending of `null`: `HeaderFieldDef`
 * allows a `Lookup` field without a registry only in the domain (`SetLookup`
 * is called separately), but a form that shows a registry choice and chooses nothing
 * would return this as "saved", although the field would never
 * get any registry.
 */
export type HeaderFieldBlocker = 'CodeEmpty' | 'CodeInvalid' | 'Label' | 'LookupRequired';

/** Why the draft cannot be saved yet; `null` — it can. */
export function whyCannotSaveHeaderField(draft: HeaderFieldDraft): HeaderFieldBlocker | null {
  if (draft.code.trim().length === 0) return 'CodeEmpty';
  if (!/^[A-Za-z][A-Za-z0-9_]{0,63}$/.test(draft.code)) return 'CodeInvalid';

  if (Object.values(draft.labelL10n).every((text) => text.trim().length === 0)) return 'Label';

  if (draft.dataType === 'Lookup' && draft.lookupRegistryDefId === null) return 'LookupRequired';

  return null;
}

/** Body of the request `PUT …/header-fields/{code}`. */
export function headerFieldBody(draft: HeaderFieldDraft): SaveHeaderFieldDefRequest {
  return {
    labelL10n: draft.labelL10n,
    ordinal: draft.ordinal,
    dataType: draft.dataType,
    isRequired: draft.isRequired,

    // ⛔ Only for Lookup — otherwise a stale value from the form (the type was switched, the
    // registry choice was not reset) would go into the PUT of a field to which a registry does
    // not belong at all (mutation proof: remove this condition — the test catches it).
    lookupRegistryDefId: draft.dataType === 'Lookup' ? draft.lookupRegistryDefId : null,
    // An empty string removes the role; the form always knows the current one.
    systemRole: draft.systemRole,
  };
}
