import { describe, expect, it } from 'vitest';
import type { DocumentIssues, IssueItem } from '../issues/documentIssuesModel';
import { issuesOutsideRules, validationToastOf } from '../validationToast';

function item(kind: IssueItem['kind'], severity: IssueItem['severity'], count: number): IssueItem {
  return { kind, severity, count } as unknown as IssueItem;
}

const doc = (...items: IssueItem[]): DocumentIssues => ({ items, checked: true });

describe('validate-vs-issues: тост не суперечить Issues', () => {
  it('AC-0/AC-2: правила чисті, а в Issues червоний розрахунок (348) — тост не зелений і називає число', () => {
    const outside = issuesOutsideRules(doc(item('calc', 'error', 348)));
    const toast = validationToastOf(0, 0, outside);

    expect(toast.color).toBe('statusError');
    expect(toast.key).toBe('document.validation.issuesErrors');
    expect(toast.count).toBe(348);
    expect(toast.offerIssues).toBe(true);
  });

  it('AC-2: лише попередження — жовтий; 0 і 0 — зелений із текстом про те, що перевірено', () => {
    expect(validationToastOf(0, 0, issuesOutsideRules(doc(item('calc', 'warning', 3)))).color).toBe('statusWarning');
    expect(validationToastOf(0, 2).color).toBe('statusWarning');

    const clean = validationToastOf(0, 0, issuesOutsideRules(doc()));
    expect(clean.color).toBe('green');
    expect(clean.key).toBe('document.validation.clean');
    expect(clean.offerIssues).toBe(false);
  });

  it('AC-1: помилки правил і пункти Issues разом — обидва числа; пункти правил із Issues не рахуються двічі', () => {
    const outside = issuesOutsideRules(doc(item('rule', 'error', 5), item('header', 'error', 1), item('required', 'error', 2)));
    expect(outside).toEqual({ errors: 2, warnings: 0 });

    const toast = validationToastOf(5, 0, outside);
    expect(toast.key).toBe('document.validation.errorsIssues');
    expect(toast.count).toBe(5);
    expect(toast.issues).toBe(2);
    expect(validationToastOf(5, 0).key).toBe('document.validationErrors');
  });
});
