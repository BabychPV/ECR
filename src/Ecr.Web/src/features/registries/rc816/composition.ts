import type { components } from '@/api/schema';
import type { RegistryDefinitionDto, RegistryFieldSaveDto } from '@/api/types';
import { normalizeDecimal } from '@/shared/format/decimal';
import { normalizeUserDecimal } from '@/shared/format/userDecimal';

/**
 * Registry composition (`FR-8.16`, `D-155`, FEATURE-REGISTRY-TABLES §4.8): a `Lookup` field
 * of the child registry declares its row a PART of the parent.
 *
 * ⛔ Everything here only reads the description the server returns. The composition rules (one field, another
 * registry, no cycles, required, non-temporal child) are checked by
 * `RegistryCompositionRules.Validate`; the client warns in advance, and does not decide in its place.
 */

/** What to do with the parts when the parent is deleted. */
export type ParentDeletePolicy = NonNullable<components['schemas']['ParentDeletePolicy']>;

/** Parent-deletion policies in display order; the first is the server default. */
export const ParentDeletePolicies: readonly ParentDeletePolicy[] = ['Restrict', 'Cascade'];

/** The "child → parent" composition link, as the child's `relations[]` describes it. */
export interface CompositionLink {
  /** The child's composition field. */
  readonly fieldCode: string;
  /** The parent registry. */
  readonly parentRegistryDefId: number;
  /** Parent registry code; `null` — the server did not find a name. */
  readonly parentRegistryCode: string | null;
  /** Parent-deletion policy. */
  readonly onParentDelete: ParentDeletePolicy;
}

/**
 * The registry's composition field — the link to its parent; `null` — the registry is nobody's part.
 *
 * ⚠ Taken from `relations[]`, not from `fields[]`: `RegistryFieldDto` does not carry the composition flag
 * (the server lacks `fields[].relationKind` — named in the line's report), and a link of kind `Composition`
 * is built by the server exactly from the field (`RegistryDefinitionHandlers.Relations`).
 */
export function compositionOf(definition: Pick<RegistryDefinitionDto, 'relations'>): CompositionLink | null {
  const relation = definition.relations.find(
    (item) => item.kind === 'Composition' && item.fieldCode !== null && item.targetRegistryDefId !== null,
  );
  if (relation === undefined) return null;

  return {
    fieldCode: relation.fieldCode as string,
    parentRegistryDefId: relation.targetRegistryDefId as number,
    parentRegistryCode: relation.targetRegistryCode,
    onParentDelete: relation.onParentDelete ?? 'Restrict',
  };
}

/** Composition flags of a new field in the constructor draft. */
export interface CompositionDraft {
  /** `Composition` — the field makes the entry a part of the parent; otherwise an ordinary reference. */
  readonly relationKind?: 'Composition' | null;
  /** Parent-deletion policy; only for composition. */
  readonly onParentDelete?: ParentDeletePolicy | null;
}

/** Whether the draft field is a composition. */
export function isComposition(draft: CompositionDraft & { readonly dataType: string }): boolean {
  return draft.dataType === 'Lookup' && draft.relationKind === 'Composition';
}

/**
 * The part of the new-field save body that concerns composition.
 *
 * ⛔ `isRequired: true` for composition is not a form choice but a server condition
 * (`err.ECR-REG-0422.compositionNotRequired`): a part without a parent is never visible. For other fields
 * explicit `null`s are returned — "ordinary reference", and the existing `isRequired` value is not touched.
 */
export function compositionSave(
  draft: CompositionDraft & { readonly dataType: string },
): Pick<RegistryFieldSaveDto, 'relationKind' | 'onParentDelete'> & { isRequired?: true } {
  if (!isComposition(draft)) return { relationKind: null, onParentDelete: null };

  return {
    relationKind: 'Composition',
    onParentDelete: draft.onParentDelete ?? 'Restrict',
    isRequired: true,
  };
}

/** Composition flags of a new field, read from the server draft. */
export function compositionFromSave(field: Pick<RegistryFieldSaveDto, 'relationKind' | 'onParentDelete'>): CompositionDraft {
  return field.relationKind === 'Composition'
    ? { relationKind: 'Composition', onParentDelete: field.onParentDelete ?? 'Restrict' }
    : {};
}

/** The reason the server will refuse the composition — a text key. */
export type CompositionIssue =
  | 'registries.rc816.issueMoreThanOne'
  | 'registries.rc816.issueTargetSelf'
  | 'registries.rc816.issueTemporal'
  | 'registries.rc816.issueNoTarget';

/**
 * What is wrong with the new field's composition — before saving, in words, not by a `422` refusal.
 *
 * @param definition The description of the registry the field is added to.
 * @param draft The new field.
 * @param otherNew The other new fields of this session (a second composition field among them is a violation too).
 */
export function compositionIssues(
  definition: Pick<RegistryDefinitionDto, 'id' | 'isTemporal' | 'relations'>,
  draft: CompositionDraft & { readonly dataType: string; readonly lookupRegistryDefId: number | null },
  otherNew: readonly (CompositionDraft & { readonly dataType: string })[],
): CompositionIssue[] {
  if (!isComposition(draft)) return [];

  const issues: CompositionIssue[] = [];
  if (compositionOf(definition) !== null || otherNew.some((field) => field !== draft && isComposition(field))) {
    issues.push('registries.rc816.issueMoreThanOne');
  }
  if (draft.lookupRegistryDefId === null) issues.push('registries.rc816.issueNoTarget');
  else if (draft.lookupRegistryDefId === definition.id) issues.push('registries.rc816.issueTargetSelf');
  if (definition.isTemporal) issues.push('registries.rc816.issueTemporal');

  return issues;
}

/** Template of the "Sum of children" rule (`childSum`, FEATURE-REGISTRY-TABLES §6). */
export interface ChildSumRule {
  /** Rule code. */
  readonly code: string;
  /** Child registry. */
  readonly child: string;
  /** The child field that is summed. */
  readonly field: string;
  /** Sum target — as a string, without losing digits. */
  readonly target: string;
  /** Tolerance — as a string. */
  readonly tolerance: string;
  /** Violation level. */
  readonly severity: string;
}

/** ⛔ The same reading as on the server (`RegistryRuleTemplates.Number`): in a text no comma and no exponent. */
function numberParameter(value: unknown): string | null {
  if (typeof value === 'number' && Number.isFinite(value)) return String(value);
  if (typeof value === 'string' && normalizeDecimal(value) !== null) return value.trim();
  return null;
}

/**
 * Active "Sum of children" rules of the parent — parameters of the live Σ indicator.
 *
 * ⛔ The rule expression is NOT parsed (§6: "the rule expression is not parsed on the client"): the indicator
 * reads exactly the parameters from which the server generated the expression (`RegistryRuleTemplates`). A rule with
 * incomplete parameters is skipped — an invented target would show "✓" where the server will say otherwise.
 */
export function childSumRules(definition: Pick<RegistryDefinitionDto, 'rules'>): ChildSumRule[] {
  const rules: ChildSumRule[] = [];

  for (const rule of definition.rules) {
    if (!rule.isActive || rule.parametersJson === null) continue;

    let parameters: unknown;
    try {
      parameters = JSON.parse(rule.parametersJson);
    } catch {
      continue;
    }
    if (parameters === null || typeof parameters !== 'object') continue;

    const p = parameters as Record<string, unknown>;
    const target = numberParameter(p['target']);
    const tolerance = 'tolerance' in p ? numberParameter(p['tolerance']) : '0';
    if (
      p['template'] !== 'childSum'
      || typeof p['child'] !== 'string'
      || typeof p['field'] !== 'string'
      || target === null
      || tolerance === null
      || tolerance.startsWith('-')
    ) {
      continue;
    }

    rules.push({
      code: rule.code,
      child: p['child'],
      field: p['field'],
      target,
      tolerance,
      severity: rule.severity,
    });
  }

  return rules;
}

/** A decimal number without losing digits: `units × 10^-scale`. */
export interface Decimal {
  readonly units: bigint;
  readonly scale: number;
}

/** The largest exponent still worth reading: the scale of .NET `decimal` is 28. */
const MaxDecimalExponent = 28;

const DecimalPattern =/^([+-]?)(\d*)(?:\.(\d*))?(?:[eE]([+-]?\d+))?$/;

/**
 * Reads a number: the server's invariant notation (`12.5`, `1E-05`) or one entered by a person under the
 * server's rules (`normalizeUserDecimal`: `12,5`, `1 234,5`). `null` — not a number or ambiguous
 * (`1,234`): Σ does not guess what the server would reject anyway.
 *
 * ⚠ `BigInt`, not `Number`: a gas composition is dozens of values with six digits, and Σ in double
 * precision would give `99.99999999999999` where the server (decimal) computes exactly `100`.
 */
export function parseDecimal(raw: string): Decimal | null {
  const read = normalizeUserDecimal(raw);
  if (read.kind !== 'number') return null;

  const match = DecimalPattern.exec(read.text);
  if (match === null) return null;

  const [, sign = '', whole = '', fraction = '', exponent = '0'] = match;
  if (whole.length === 0 && fraction.length === 0) return null;
  // ⛔ The exponent only within .NET `decimal` (28 digits): otherwise `1e-100000000` would force
  // computing `10n ** 100000000n` on EVERY Σ render (the tab hangs), and one more digit is a `RangeError` in render
  // and the route boundary unmounts the editor with all unsaved edits. The server will not accept such a value.
  if (Math.abs(Number(exponent)) > MaxDecimalExponent) return null;

  let units = BigInt(`${whole}${fraction}` || '0');
  let scale = fraction.length - Number(exponent);
  if (scale < 0) {
    units *= 10n ** BigInt(-scale);
    scale = 0;
  }

  return { units: sign === '-' ? -units : units, scale };
}

function aligned(a: Decimal, b: Decimal): [bigint, bigint, number] {
  const scale = Math.max(a.scale, b.scale);
  return [a.units * 10n ** BigInt(scale - a.scale), b.units * 10n ** BigInt(scale - b.scale), scale];
}

/** Sum of numbers; non-numeric and empty values are not added but counted separately. */
export function sumDecimals(values: readonly (string | null | undefined)[]): { sum: Decimal; skipped: number } {
  let sum: Decimal = { units: 0n, scale: 0 };
  let skipped = 0;

  for (const value of values) {
    if (value === null || value === undefined || value.trim() === '') continue;
    const parsed = parseDecimal(value);
    if (parsed === null) {
      skipped += 1;
      continue;
    }
    const [x, y, scale] = aligned(sum, parsed);
    sum = { units: x + y, scale };
  }

  return { sum, skipped };
}

/** Invariant number notation without extra trailing fraction zeros (`100.0002`, `-0.5`, `0`). */
export function formatDecimal(value: Decimal): string {
  const negative = value.units < 0n;
  const digits = (negative ? -value.units : value.units).toString().padStart(value.scale + 1, '0');
  const whole = digits.slice(0, digits.length - value.scale);
  const fraction = digits.slice(digits.length - value.scale).replace(/0+$/, '');
  const text = fraction.length > 0 ? `${whole}.${fraction}` : whole;
  return negative && text !== '0' ? `-${text}` : text;
}

/** Whether `|sum − target| ≤ tolerance` — the same bound as in the generated expression (`<=`). */
export function withinTolerance(sum: Decimal, target: string, tolerance: string): boolean | null {
  const goal = parseDecimal(target);
  const slack = parseDecimal(tolerance);
  if (goal === null || slack === null) return null;

  const [s, g, scale] = aligned(sum, goal);
  const diff: Decimal = { units: s > g ? s - g : g - s, scale };
  const [d, t] = aligned(diff, { units: slack.units < 0n ? -slack.units : slack.units, scale: slack.scale });
  return d <= t;
}
