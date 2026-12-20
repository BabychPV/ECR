import type { PermitType, PermitTypeRule } from '@/features/permits/api/types';
import { codeFromName, displayName, uniqueCode } from '../dialogs/ops';

/*
 * Permit type checks (Permits, PM-08c): a flat list for the Checks tab and adding
 * a new one. A check belongs either to the type header (`type.rules`) or to a table (`table.rules`).
 */

/** Check levels in the contract. */
export const RuleSeverities = ['Warn', 'Block'] as const;

/** Check level. */
export type RuleSeverity = (typeof RuleSeverities)[number];

/** What the check belongs to. */
export type RuleScope =
  | { readonly kind: 'permit' }
  | { readonly kind: 'table'; readonly tableCode: string; readonly tableName: string };

/** Row of the Checks tab. */
export interface RuleRow {
  /** Unique row key: scope plus code. */
  readonly key: string;
  readonly rule: PermitTypeRule;
  readonly scope: RuleScope;
}

/** All type checks: first type level, then by tables in composition order. */
export function flattenRules(type: PermitType): RuleRow[] {
  const rows: RuleRow[] = type.rules.map((rule) => ({
    key: `permit:${rule.code}`,
    rule,
    scope: { kind: 'permit' },
  }));

  for (const table of type.tables) {
    for (const rule of table.rules) {
      rows.push({
        key: `table:${table.code}:${rule.code}`,
        rule,
        scope: { kind: 'table', tableCode: table.code, tableName: displayName(table.nameL10n) },
      });
    }
  }

  return rows;
}

/** How many checks the type has (for the tab counter). */
export function countRules(type: PermitType): number {
  return type.tables.reduce((sum, table) => sum + table.rules.length, type.rules.length);
}

/** What the person enters in the "Add a check" dialog. */
export interface RuleInput {
  readonly name: string;
  readonly expression: string;
  readonly severity: RuleSeverity;
}

/** Check form errors: name and expression are required. */
export function validateRuleInput(input: Pick<RuleInput, 'name' | 'expression'>): {
  name: boolean;
  expression: boolean;
} {
  return { name: input.name.trim().length === 0, expression: input.expression.trim().length === 0 };
}

/**
 * Check for the request: a code from the name, unique among all type checks.
 *
 * ⚠ Uniqueness is broader than the server requires (it compares within one list): identical
 * codes in the header and in a table read in the rule log as one check.
 */
export function buildRule(input: RuleInput, existingCodes: readonly string[]): PermitTypeRule {
  return {
    code: uniqueCode(codeFromName(input.name, 'snake', 'Check'), existingCodes),
    nameL10n: { en: input.name.trim() },
    expression: input.expression.trim(),
    severity: input.severity,
  };
}

/** Codes of all type checks. */
export function allRuleCodes(type: PermitType): string[] {
  return flattenRules(type).map((row) => row.rule.code);
}
