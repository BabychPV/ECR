import { EcrApiError } from '@/api/client';
import type {
  AirImportOptions,
  AirPreview,
  ImportFieldSpec,
  ImportIssue,
  ImportSpec,
  MissingReference,
  MissingResolutionRequest,
} from '../airTypes';

/*
 * Model of the limits import wizard (NAE plan N5): pure, no React. Everything that decides whether one can proceed lives here:
 * building the `request`, resolving missing NAE, confirming replacement of other permits, the «stale» preview.
 */

export type ImportStep = 'scope' | 'file' | 'mapping' | 'preview' | 'apply';
export const ImportSteps: readonly ImportStep[] = ['scope', 'file', 'mapping', 'preview', 'apply'];

/** Region without sections: code `-` (contract). */
export const NoArea = '-';

export type ResolutionChoice = 'unset' | 'skip' | 'create';

export interface Resolution {
  readonly choice: ResolutionChoice;
  /** Tree node id (string); required for `create`. */
  readonly createUnder: string;
}

export const UnsetResolution: Resolution = { choice: 'unset', createUnder: '' };

export interface ImportDraft {
  readonly file: File | null;
  /** REGION picker value (`scopeModel`): Registry — record id, List — chosen text, Text — typed text. */
  readonly region: string;
  /** AREA picker value, the same; empty — no section. */
  readonly area: string;
  readonly profileCode: string;
  /** Editable specification; `null` — the saved profile works as is. */
  readonly spec: ImportSpec | null;
  readonly resolutions: Readonly<Record<string, Resolution>>;
  /** The person confirmed replacement of rows of OTHER permits. */
  readonly confirmedReplace: boolean;
}

export const EmptyDraft: ImportDraft = {
  file: null,
  region: '',
  area: '',
  profileCode: '',
  spec: null,
  resolutions: {},
  confirmedReplace: false,
};

/** Region/section code: no surrounding spaces, uppercase (as the NAE tree stores them). */
export function normalizeCode(value: string): string {
  return value.trim().toLocaleUpperCase('en-US');
}

/** An empty section — «region without sections» (`-`). */
export function normalizeArea(value: string): string {
  const code = normalizeCode(value);

  return code === '' ? NoArea : code;
}

export function resolutionKey(missing: Pick<MissingReference, 'kind' | 'code'>): string {
  return `${missing.kind}|${missing.code}`;
}

/** Person's decision → part of the request `resolutions`; without a row choice there is none. */
export function toRequestResolutions(
  missing: readonly MissingReference[],
  resolutions: Readonly<Record<string, Resolution>>,
): MissingResolutionRequest[] {
  const out: MissingResolutionRequest[] = [];

  for (const item of missing) {
    const resolution = resolutions[resolutionKey(item)];
    if (resolution === undefined || resolution.choice === 'unset') continue;
    if (resolution.choice === 'skip') {
      out.push({ kind: item.kind, code: item.code, action: 'skip' });
      continue;
    }
    if (resolution.createUnder !== '') {
      out.push({ kind: item.kind, code: item.code, action: 'create', createUnder: resolution.createUnder });
    }
  }

  return out;
}

/** Missing ones with no decision or an incomplete one (`create` without a node). */
export function unresolved(
  missing: readonly MissingReference[],
  resolutions: Readonly<Record<string, Resolution>>,
): readonly MissingReference[] {
  return missing.filter((item) => {
    const resolution = resolutions[resolutionKey(item)];
    if (resolution === undefined || resolution.choice === 'unset') return true;

    return resolution.choice === 'create' && resolution.createUnder === '';
  });
}

/**
 * `request` body. An unsaved specification (`spec`) wins over the profile. Region/section are not part of it: they are carried by
 * separate form fields (`scopeFormFields`, AIR-ON-AIR). `preview` — fingerprint and decisions for `apply`; for `analyse` they are not passed.
 */
export function buildOptions(
  draft: ImportDraft,
  extra: {
    readonly missing?: readonly MissingReference[];
    readonly ownerKeys?: readonly string[];
    readonly fingerprint?: string;
    readonly baseVersion?: string | null | undefined;
  } = {},
): AirImportOptions {
  const resolutions = toRequestResolutions(extra.missing ?? [], draft.resolutions);

  return {
    ...(draft.spec === null
      ? draft.profileCode === ''
        ? {}
        : { profileCode: draft.profileCode }
      : { spec: draft.spec }),
    ...(resolutions.length > 0 ? { resolutions } : {}),
    ...(extra.ownerKeys !== undefined && extra.ownerKeys.length > 0 ? { confirmedOtherOwners: extra.ownerKeys } : {}),
    ...(extra.fingerprint === undefined ? {} : { expectedFingerprint: extra.fingerprint }),
    ...(extra.baseVersion === undefined || extra.baseVersion === null ? {} : { baseVersion: extra.baseVersion }),
  };
}

/**
 * Why a request with the workbook never got an answer (P1 UAT 07.11): `fileUnreadable` — the browser can no longer read the chosen
 * file (it was saved in Excel, moved or deleted after it was chosen: Chrome refuses the upload, `fetch` rejects with a
 * `TypeError` and no HTTP status); `network` — the file is readable, the server was not reached. `null` — not such a failure (an
 * answer of the server, shown by `ErrorAlert` with its own text).
 *
 * ⚠ Without this the wizard showed the generic «The request failed» for every retry and the user had no way forward.
 */
export type SendFailure = 'fileUnreadable' | 'network';

export async function sendFailureOf(error: unknown, file: File | null): Promise<SendFailure | null> {
  if (error instanceof EcrApiError || !(error instanceof TypeError)) return null;
  if (file === null) return 'network';

  return (await readable(file)) ? 'network' : 'fileUnreadable';
}

/** Reads the first byte of the file: a file changed or removed on disk after it was chosen fails (`NotReadableError`). */
function readable(file: File): Promise<boolean> {
  return new Promise((resolve) => {
    try {
      const reader = new FileReader();
      reader.onload = () => resolve(true);
      reader.onerror = () => resolve(false);
      reader.readAsArrayBuffer(file.slice(0, 1));
    } catch {
      resolve(false);
    }
  });
}

/** The «File» step can be completed: there is an `.xlsx` file (the scope is checked by the «Region and section» step, `scopeProblem`). */
export function fileStepProblem(draft: ImportDraft): 'file' | 'extension' | null {
  if (draft.file === null) return 'file';
  if (!/\.xlsx$/i.test(draft.file.name)) return 'extension';

  return null;
}

/** Owners whose rows will be replaced — `ownerKey` for `confirmedOtherOwners` (only after the person's confirmation). */
export function confirmedOwnerKeys(preview: AirPreview, confirmed: boolean): readonly string[] {
  const { replace } = preview.preview;

  return confirmed && replace.confirmationRequired ? replace.otherOwners.map((owner) => owner.ownerKey) : [];
}

export interface ApplyGate {
  readonly allowed: boolean;
  /** What is missing (for the hint near the button); empty when allowed. */
  readonly reasons: readonly ('errors' | 'unresolved' | 'confirm' | 'stale')[];
}

/** Catalog key of «the referenced code is not in the target registry» (`RegistryImportKeys.ReferenceMissing`). */
export const ReferenceMissingKey = 'err.ECR-IMP-0422.regReferenceMissing';

/** Reference kind of the NAE tree (`INaeResolver.NaeKind`). */
export const NaeReferenceKind = 'nae';

/**
 * A finding «this NAE code is not in the NAE tree» (pass 2, 07.11): the server reports it as an error (the apply refuses while
 * it is undecided), but it is NOT a defect of the file — the preview resolves it with «create under a node» / «skip», so it is
 * shown in the missing-NAE warning group, not among the file errors. An unknown substance stays a file error.
 */
export function isMissingNaeFinding(issue: ImportIssue): boolean {
  return issue.severity === 'Error' && issue.messageKey === ReferenceMissingKey && issue.args?.['kind'] === NaeReferenceKind;
}

/** Errors the file itself has (the user must fix the file): every error except the missing-NAE findings. */
export function fileErrorIssues(issues: readonly ImportIssue[]): readonly ImportIssue[] {
  return issues.filter((issue) => issue.severity === 'Error' && !isMissingNaeFinding(issue));
}

/**
 * Whether apply is possible: the server allows it (`canApply`: no errors), all missing NAE are resolved, replacement of other
 * permits is confirmed, and the preview is fresh (parameters have not changed since it).
 *
 * ⚠ Pass 2 (07.11): «the file has errors» only for errors of the FILE. Undecided missing NAE are «unresolved»; decided ones
 * make the preview stale until it is run again. If the server still refuses (`canApply` false) with nothing else to explain it,
 * the reason is «errors» again — Apply is never enabled against the server's verdict.
 */
export function applyGate(preview: AirPreview, draft: ImportDraft, stale: boolean): ApplyGate {
  const reasons: ('errors' | 'unresolved' | 'confirm' | 'stale')[] = [];
  const body = preview.preview;
  const open = unresolved(body.missing, draft.resolutions).length;

  if (fileErrorIssues(body.issues).length > 0 || (!body.canApply && open === 0 && !stale)) reasons.push('errors');
  if (open > 0) reasons.push('unresolved');
  if (body.replace.confirmationRequired && !draft.confirmedReplace) reasons.push('confirm');
  if (stale) reasons.push('stale');

  return { allowed: reasons.length === 0, reasons };
}

/**
 * Label of what the preview depends on: file, profile/specification, region, section, decisions. A different label =
 * the preview is stale and `apply` without a new preview is rejected by the server (`regPlanChanged`).
 */
export function previewSignature(draft: ImportDraft, missing: readonly MissingReference[]): string {
  const file = draft.file === null ? '' : `${draft.file.name}:${String(draft.file.size)}:${String(draft.file.lastModified)}`;

  return JSON.stringify([
    file,
    draft.profileCode,
    draft.spec,
    normalizeCode(draft.region),
    normalizeArea(draft.area),
    toRequestResolutions(missing, draft.resolutions),
  ]);
}

export function warningIssues(issues: readonly ImportIssue[]): readonly ImportIssue[] {
  return issues.filter((issue) => issue.severity === 'Warning');
}

/** Errors first, then by file row: the person first sees what blocks. */
export function sortIssues(issues: readonly ImportIssue[]): readonly ImportIssue[] {
  const rank = (issue: ImportIssue): number => (issue.severity === 'Error' ? 0 : 1);

  return [...issues].sort((a, b) => rank(a) - rank(b) || (a.row ?? 0) - (b.row ?? 0));
}

/* ───────────────────────── mapping editor (RegistryImportSpec) ───────────────────────── */

/** Header variants are separated by `|`: this is how the person sees and writes them (mockup). */
export function patternsToText(patterns: readonly string[] | undefined): string {
  return (patterns ?? []).join(' | ');
}

export function textToPatterns(text: string): string[] {
  return text
    .split('|')
    .map((part) => part.trim())
    .filter((part) => part !== '');
}

export function specFields(spec: ImportSpec): readonly ImportFieldSpec[] {
  return spec.fields ?? [];
}

/** Replaces the field by index; the rest of the specification is unchanged. */
export function withField(spec: ImportSpec, index: number, patch: Partial<ImportFieldSpec>): ImportSpec {
  const fields = specFields(spec).map((field, at) => (at === index ? { ...field, ...patch } : field));

  return { ...spec, fields };
}

export function withoutField(spec: ImportSpec, index: number): ImportSpec {
  return { ...spec, fields: specFields(spec).filter((_, at) => at !== index) };
}

export function withNewField(spec: ImportSpec, name: string): ImportSpec {
  return { ...spec, fields: [...specFields(spec), { name, patterns: [], level: 'Child', parser: 'Text' }] };
}

/**
 * The first field that points at nothing — no column letter and no header text (a field just added in the editor); `null` —
 * every field has one. Such a field may be READ (the server reports it as «column not found»), but a profile cannot be saved
 * with it (`422 regSpecInvalid`): the editor highlights it and blocks «Save as profile…».
 */
export function fieldWithoutColumn(spec: ImportSpec): string | null {
  const field = specFields(spec).find(lacksColumn);

  return field === undefined ? null : (field.name ?? '');
}

/** A field has neither a column letter nor header text. */
export function lacksColumn(field: ImportFieldSpec): boolean {
  return (field.column ?? '').trim() === '' && (field.patterns ?? []).length === 0;
}

/** A file column the editor offers for a field: letter and the header text found there. */
export interface FileColumnOption {
  readonly value: string;
  readonly label: string;
}

/**
 * Columns of the analysed file (mapped and unmapped) for the field editor's column picker, in file order: `B — Цех`. A letter
 * the specification already names but the header report does not list (a column past the header) is kept, so the picker never
 * hides the current value.
 */
export function fileColumnOptions(
  columns: readonly { readonly column: number; readonly columnLetter: string; readonly headerText: string }[],
  current: readonly (string | null | undefined)[] = [],
): FileColumnOption[] {
  const byLetter = new Map<string, { order: number; label: string }>();
  for (const column of columns) {
    if (byLetter.has(column.columnLetter)) continue;
    const text = column.headerText.replace(/\s+/g, ' ').trim();
    const shown = text.length > 60 ? `${text.slice(0, 60)}…` : text;
    byLetter.set(column.columnLetter, { order: column.column, label: shown === '' ? column.columnLetter : `${column.columnLetter} — ${shown}` });
  }
  for (const letter of current) {
    const value = (letter ?? '').trim().toUpperCase();
    if (value !== '' && !byLetter.has(value)) byLetter.set(value, { order: Number.MAX_SAFE_INTEGER, label: value });
  }

  return [...byLetter.entries()]
    .sort((a, b) => a[1].order - b[1].order || a[0].localeCompare(b[0]))
    .map(([value, { label }]) => ({ value, label }));
}

/** A specification as text that does not depend on the order of keys; an absent value and `null` are the same. */
function canonical(value: unknown): string {
  if (Array.isArray(value)) return `[${value.map(canonical).join(',')}]`;
  if (value !== null && typeof value === 'object') {
    const entries = Object.entries(value as Record<string, unknown>)
      .filter(([, item]) => item !== undefined && item !== null)
      .sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0));

    return `{${entries.map(([key, item]) => `${JSON.stringify(key)}:${canonical(item)}`).join(',')}}`;
  }

  return JSON.stringify(value) ?? 'null';
}

/**
 * What the file was last read with: a specification, `null` — the profile of the draft, `UnknownRead` — not known any more (a
 * profile was saved from edits the file was not re-read with): a re-read is due whatever the mapping in hand.
 */
export const UnknownRead = 'unknown';
export type AnalysedSpec = ImportSpec | null | typeof UnknownRead;

/**
 * The file was read with another mapping than the one in hand: «Next: preview» waits for a re-read. `null` stands for the
 * profile's own specification (`profileSpec`; `undefined` while it is read).
 *
 * ⚠ UX 20.11: compared by content, not by reference — «Edit mapping» opened and nothing changed (or a change undone) no longer
 * asks for a re-read of the very same mapping.
 */
export function specPending(current: ImportSpec | null, analysed: AnalysedSpec, profileSpec: ImportSpec | undefined): boolean {
  if (analysed === UnknownRead) return true;
  if (current === analysed) return false;
  const now = current ?? profileSpec;
  const read = analysed ?? profileSpec;
  if (now === undefined || read === undefined) return true;

  return canonical(now) !== canonical(read);
}

/** The specification can be saved/analysed: every field has a name, names are unique. */
export function specProblem(spec: ImportSpec): 'nameRequired' | 'nameDuplicate' | null {
  const seen = new Set<string>();

  for (const field of specFields(spec)) {
    const name = (field.name ?? '').trim();
    if (name === '') return 'nameRequired';
    if (seen.has(name.toLocaleLowerCase())) return 'nameDuplicate';
    seen.add(name.toLocaleLowerCase());
  }

  return null;
}

/** `409 ECR-REG-0409` keys of «Save as profile…» (`AirLimitsKeys` on the server). */
export const ProfileCodeTakenKey = 'err.ECR-REG-0409.profileCodeTaken';
export const ProfileBuiltInKey = 'err.ECR-REG-0409.profileBuiltIn';

/**
 * Why «Save as profile…» was refused for the code (pass 2, 07.11): `taken` — a profile with the code exists (the form offers
 * «Overwrite» or «Choose another code»); `builtIn` — the shipped profile, never overwritten (only «Choose another code»).
 * `null` — another refusal, shown as is.
 */
export function profileSaveConflict(error: unknown): 'taken' | 'builtIn' | null {
  if (!(error instanceof EcrApiError) || error.problem.errorCode !== 'ECR-REG-0409') return null;
  const key = error.problem.extensions2?.['messageKey'];
  if (key === ProfileCodeTakenKey) return 'taken';
  if (key === ProfileBuiltInKey) return 'builtIn';

  return null;
}

/** A refused «Save as profile…» the form answers with «Overwrite» / «Choose another code». */
export interface ProfileSaveConflict {
  readonly code: string;
  readonly name: string;
  readonly kind: 'taken' | 'builtIn';
}

/** Profile code for «Save as new»: Latin letters, digits, `_`; uppercase letter. */
export function profileCodeProblem(code: string): boolean {
  return !/^[A-Z][A-Z0-9_]{1,63}$/.test(code);
}

/** Cyrillic (ru, uk, kz) → Latin for a profile code: a Cyrillic name gives a readable code too (UX 20.11). */
const Translit: Readonly<Record<string, string>> = {
  а: 'a', б: 'b', в: 'v', г: 'g', ґ: 'g', д: 'd', е: 'e', ё: 'yo', є: 'ye', ж: 'zh', з: 'z', и: 'i', і: 'i', ї: 'yi', й: 'y',
  к: 'k', л: 'l', м: 'm', н: 'n', о: 'o', п: 'p', р: 'r', с: 's', т: 't', у: 'u', ф: 'f', х: 'kh', ц: 'ts', ч: 'ch', ш: 'sh',
  щ: 'shch', ъ: '', ы: 'y', ь: '', э: 'e', ю: 'yu', я: 'ya', ә: 'a', ғ: 'g', қ: 'q', ң: 'n', ө: 'o', ұ: 'u', ү: 'u', һ: 'h',
};

export function transliterate(text: string): string {
  return [...text].map((char) => Translit[char.toLocaleLowerCase('ru-RU')] ?? char).join('');
}

/**
 * Code generated from the profile name (UX 20.11: the user gives a name only, and may still change the code): Cyrillic is
 * transliterated, Latin letters and digits upper case, the rest `_`; a name with nothing of that (only signs) gives `''`.
 */
export function profileCodeFrom(name: string): string {
  const code = transliterate(name)
    .toLocaleUpperCase('en-US')
    .replace(/[^A-Z0-9]+/g, '_')
    .replace(/^_+|_+$/g, '')
    .slice(0, 62);
  if (code === '') return '';

  return /^[A-Z]/.test(code) ? code : `P_${code}`;
}
