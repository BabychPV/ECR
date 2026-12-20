import type {
  SaveTableRelationRequest,
  TableRelationDto,
  TableRelationKind,
  TemplateStructureDto,
} from '@/api/types';

/**
 * Relation draft between tables in the editor (`ФВ-2.12`, `ФВ-2.13`).
 *
 * ⚠ A type separate from `TableRelationDto`. The DTO has `id`, `isEditable` and table
 * codes — all three are computed by the server, and the form sets none of them. Editing
 * the DTO directly would mean the form holds fields that are sent nowhere, and
 * sooner or later someone would try to change `isEditable` in it.
 */
export interface RelationDraft {
  /** Relation code; unchanged after creation — it is its address in the API. */
  readonly code: string;
  readonly sourceTableDefId: number | null;
  readonly targetTableDefId: number | null;
  readonly relationKind: TableRelationKind;
  readonly matchJson: string;
  readonly mapJson: string;
  readonly onSourceChange: number;
  readonly isActive: boolean;

  /** Whether this is a new draft: the code of a new one can still be typed. */
  readonly isNew: boolean;
}

/**
 * Relation kinds — exactly those in the domain list.
 *
 * ⛔ The list is written out, not assembled from a string: the label `t(\`tables.kind.${kind}\`)`
 * is invisible to the guard «every string the client asks for is in the catalog», and
 * a new relation kind would silently appear on screen as `⟦tables.kind.…⟧`
 * (`D2-172`).
 */
export const RelationKinds: readonly TableRelationKind[] = [
  'Mirror',
  'Rollup',
  'Reference',
  'Cascade',
  'Check',
  'Copy',
];

/** Source-change reaction: 0 Recalc, 1 Warn, 2 Block. */
export const OnSourceChangeValues: readonly number[] = [0, 1, 2];

/** A version table in the choice list. */
export interface TableOption {
  readonly id: number;
  readonly label: string;
}

/**
 * Version tables for choosing the source and the target.
 *
 * ⛔ Taken from the version **structure**, not from a separate route: a second
 * list of the same tables would diverge from the first at the first change of
 * structure, and the form would offer a table that is no longer in the version.
 *
 * ⚠ The label carries the sheet code: table codes are unique only within a sheet, and
 * two `Main`s in the list cannot be told apart without it.
 */
export function tableOptions(structure: TemplateStructureDto | undefined): TableOption[] {
  if (structure === undefined) return [];

  return structure.sheets.flatMap((sheet) =>
    sheet.tables.map((table) => ({ id: table.id, label: `${sheet.code} · ${table.code}` })),
  );
}

/** Empty draft of a new relation. */
export function emptyDraft(): RelationDraft {
  return {
    code: '',
    sourceTableDefId: null,
    targetTableDefId: null,
    relationKind: 'Rollup',
    matchJson: '',
    mapJson: '',
    onSourceChange: 0,
    isActive: true,
    isNew: true,
  };
}

/** Draft from an existing relation — for editing. */
export function draftOf(relation: TableRelationDto): RelationDraft {
  return {
    code: relation.code,
    sourceTableDefId: relation.sourceTableDefId,
    targetTableDefId: relation.targetTableDefId,
    relationKind: relation.relationKind,
    matchJson: relation.matchJson,
    mapJson: relation.mapJson ?? '',
    onSourceChange: relation.onSourceChange,
    isActive: relation.isActive,
    isNew: false,
  };
}

/**
 * What exactly prevents saving the draft.
 *
 * ⛔ Q-336 (`table.ts`) split the same blocker into `CodeEmpty` and
 * `CodeInvalid` — here this check by code previously DID NOT EXIST at all: the form
 * accepted a code with invalid characters (`[`, `]`, `-`) and carried it to
 * the network, where only the server rejected it (`EcrCode.Create`, `ECR-CFG-0422` —
 * the very validator that constructs `TableRelationDef`,
 * `TableRelationHandlers.cs`). Now the client catches the same thing BEFORE the request, like
 * the neighbouring forms (`sheet.ts`, `column.ts`, `table.ts`, `validationRule.ts`) —
 * the same code format, the same regular expression.
 */
export type RelationBlocker =
  | 'CodeEmpty'
  | 'CodeInvalid'
  | 'Source'
  | 'Target'
  | 'Self'
  | 'Match'
  | 'MatchSyntax';

/**
 * Why the draft cannot be saved yet; `null` — it can.
 *
 * ⛔ This is **not** a copy of the server rules, but the same question asked earlier.
 * The server gives each of these refusals itself (`ECR-CFG-0422` for the code, `ECR-TMPL-0422`
 * for the rest), and it remains the boundary: a form that was the only check
 * would fall at the first direct request. Here it exists exactly so as not to
 * carry to the network what will certainly come back refused.
 *
 * ⛔ A LIST is returned, not a row key. A key from here would get into `t()`
 * as a variable, and the guard «every string the client asks for is in the catalog» would not
 * see it — a label forgotten in the seed would appear on screen as `⟦tables.…⟧`
 * (`D2-172`).
 */
export function whyCannotSave(draft: RelationDraft): RelationBlocker | null {
  if (draft.code.trim().length === 0) return 'CodeEmpty';
  if (!/^[A-Za-z][A-Za-z0-9_]{0,63}$/.test(draft.code)) return 'CodeInvalid';
  if (draft.sourceTableDefId === null) return 'Source';
  if (draft.targetTableDefId === null) return 'Target';

  // ⛔ The same check as `CK_Rel_NotSelf` in the schema. Without it the user
  // would get not a form refusal but a database error.
  if (draft.sourceTableDefId === draft.targetTableDefId) return 'Self';

  // ⚠ A relation without a mapping looks configured and joins no
  // row — exactly the silent emptiness the domain catches.
  if (draft.matchJson.trim().length === 0) return 'Match';

  // ⛔ UI audit, lane 7 (`Q-337`): the form accepted absolutely any text —
  // `totally not valid syntax {{{ ??? nonsense_column_xyz` was saved
  // successfully (`200 OK`). The same live UX compromise as already works for
  // the empty field above: the client catches the obvious BEFORE the network request,
  // the server (`TableRelationDef.Apply`, `ECR-TMPL-0422`) remains the boundary.
  // The model of a structured predicate in the app (`MethodologyRule`,
  // `CalculationBinding`, `RegistryRuleDef`) is always a JSON object, so
  // not only broken syntax is rejected here, but also valid JSON that is not
  // an object (`"true"` — a cross join with no hint that this is probably
  // not what was meant).
  if (!isJsonObject(draft.matchJson)) return 'MatchSyntax';

  return null;
}

/** Whether a string is a syntactically valid JSON object (`{}` — the whole list). */
function isJsonObject(text: string): boolean {
  try {
    const parsed: unknown = JSON.parse(text);
    return typeof parsed === 'object' && parsed !== null && !Array.isArray(parsed);
  } catch {
    return false;
  }
}

/**
 * Body of the `PUT …/relations/{code}` request.
 *
 * ⚠ An empty `mapJson` goes as `null`, not as `''`: «no transfer» and
 * «transfer described by an empty string» are different states, and the second makes no sense.
 */
export function relationBody(draft: RelationDraft): SaveTableRelationRequest {
  return {
    sourceTableDefId: draft.sourceTableDefId ?? 0,
    targetTableDefId: draft.targetTableDefId ?? 0,
    relationKind: draft.relationKind,
    matchJson: draft.matchJson.trim(),
    mapJson: draft.mapJson.trim().length === 0 ? null : draft.mapJson.trim(),
    onSourceChange: draft.onSourceChange,
    isActive: draft.isActive,
  };
}
