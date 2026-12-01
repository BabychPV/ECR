import type { DocumentIssues } from './issues/documentIssuesModel';

/**
 * ✎ b26 validate-vs-issues: тост «Validate» не суперечить лічильнику Issues.
 *
 * ⛔ Раніше тост рахував лише зауваження ПРАВИЛ із відповіді перевірки (severity Error), а Issues показував ще й проблеми
 * розрахунку («Rows not calculated: a methodology step failed»), обов'язкові комірки й джерело HSE400 — оператор бачив
 * зелене «Validation passed» поруч із 348 проблемами. Тут — одне місце, де обидва числа зводяться в текст і колір.
 */
export interface IssuesOutsideRules {
  /** Червоні пункти Issues, що не з правил перевірки (розрахунок, обов'язкові комірки, джерело, посилання). */
  readonly errors: number;
  /** Жовті такі ж. */
  readonly warnings: number;
}

export interface ValidationToast {
  readonly color: 'green' | 'statusWarning' | 'statusError';
  readonly key:
    | 'document.validationErrors'
    | 'document.validation.errorsIssues'
    | 'document.validation.issuesErrors'
    | 'document.validation.issuesWarnings'
    | 'document.validation.clean';
  readonly count: number;
  /** Скільки пунктів лишилось в Issues поза результатом перевірки (для підказки/тексту з двома числами). */
  readonly issues: number;
  /** Чи варто пропонувати «Show issues». */
  readonly offerIssues: boolean;
}

const NoIssues: IssuesOutsideRules = { errors: 0, warnings: 0 };

/** Пункти Issues, яких результат перевірки не містить: усе, крім правил і шапки (вони приходять із відповіді). */
export function issuesOutsideRules(issues: DocumentIssues): IssuesOutsideRules {
  let errors = 0;
  let warnings = 0;
  for (const item of issues.items) {
    if (item.kind === 'rule' || item.kind === 'header') continue;
    if (item.severity === 'error') errors += item.count;
    else warnings += item.count;
  }

  return { errors, warnings };
}

/**
 * Що сказати після ручної перевірки.
 *
 * - помилки правил — як і раніше, червоний, їх число; якщо до них є ще пункти Issues — тут же й вони;
 * - правила чисті, але в Issues є червоне (розрахунок тощо) — червоний, число; текст не каже «passed»;
 * - лише жовте — жовтий;
 * - 0 і 0 — зелений, текст прямо каже, що перевірено.
 */
export function validationToastOf(
  ruleErrors: number,
  ruleWarnings: number,
  outside: IssuesOutsideRules = NoIssues,
): ValidationToast {
  const other = outside.errors + outside.warnings;
  if (ruleErrors > 0) {
    return other > 0
      ? { color: 'statusError', key: 'document.validation.errorsIssues', count: ruleErrors, issues: other, offerIssues: true }
      : { color: 'statusError', key: 'document.validationErrors', count: ruleErrors, issues: 0, offerIssues: true };
  }
  if (outside.errors > 0) {
    return { color: 'statusError', key: 'document.validation.issuesErrors', count: outside.errors, issues: other, offerIssues: true };
  }
  if (outside.warnings > 0 || ruleWarnings > 0) {
    const count = outside.warnings + ruleWarnings;

    return { color: 'statusWarning', key: 'document.validation.issuesWarnings', count, issues: count, offerIssues: true };
  }

  return { color: 'green', key: 'document.validation.clean', count: 0, issues: 0, offerIssues: false };
}
