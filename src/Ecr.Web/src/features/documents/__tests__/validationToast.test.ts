import { describe, expect, it } from 'vitest';
import type { IssueSummary } from '../issues/documentIssuesModel';
import { validationToastFor } from '../validationToast';

const summary = (document: [number, number], sheet: [number, number]): IssueSummary => ({
  document: { errors: document[0], warnings: document[1] },
  sheet: { errors: sheet[0], warnings: sheet[1] },
});

/** ✎ fx-issues-counters-1215: тост — з того самого підсумку, що Issues, і називає обидві області. */
describe('validationToastFor: тост не суперечить Issues', () => {
  it('на аркуші 0, у документі 24 помилки — червоний, не «немає помилок», обидві області з числами', () => {
    const toast = validationToastFor(summary([24, 25], [0, 0]), 'Equipment');

    expect(toast.color).toBe('statusError');
    expect(toast.key).toBe('document.validation.summaryErrors');
    expect(toast.params).toEqual({ errors: 24, warnings: 25, sheet: 'Equipment', sheetErrors: 0, sheetWarnings: 0 });
    expect(toast.offerIssues).toBe(true);
  });

  it('лише попередження — жовтий з тими самими областями', () => {
    const toast = validationToastFor(summary([0, 3], [0, 1]), 'Water');

    expect(toast.color).toBe('statusWarning');
    expect(toast.key).toBe('document.validation.summaryWarnings');
    expect(toast.params).toMatchObject({ warnings: 3, sheetWarnings: 1 });
  });

  it('зелений «clean» — лише коли в документі справді нічого', () => {
    expect(validationToastFor(summary([0, 0], [0, 0]), 'Water')).toMatchObject({ color: 'green', key: 'document.validation.clean', offerIssues: false });
  });
});
