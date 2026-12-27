import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { EcrApiError } from '@/api/client';
import { loadCatalog } from '@/shared/i18n';
import { problemText } from '@/shared/ui/problemText';

/**
 * X5-02: the server did NOT read the catalog (a temporary DB failure — the catalog lives in it too;
 * read failure) and sent the code in the title and `messageKey` without detail. The text in the
 * user's language is taken from the client's own catalog.
 *
 * ⛔ Before: 503 `databaseBusy` showed «ECR-SYS-0503» as the title and a Ukrainian sentence as
 * the detail — for the en/ru/kz interface, which has no Ukrainian (`D-95`).
 */

const Strings: Record<string, string> = {
  'err.ECR-SYS-0503.databaseBusy.title': 'Database temporarily unavailable',
  'err.ECR-SYS-0503.databaseBusy': 'The database is temporarily busy. Try again in a few seconds.',
  'err.ECR-USR-0409': 'User name already in use',
  'err.ECR-SUB-4221.sourceMonthNotApproved': 'Month {sourcePeriodKey} of {sourceProjectCode} is not approved.',
  'periods.monthOf': '{month} {year}',
  'periods.month.1': 'January',
  'periods.month.3': 'March',
  'periods.quarterOf': 'Q{quarter} {year}',
  'err.ECR-CALC-0422.resultsTooLarge': 'Document {documentId} for {periodKey}: too much.',
  'err.ECR-PRD-0409.openPeriods': 'Project {projectCode}: periods not locked ({count}): {periods}.',
  'err.ECR-ROW-0409.rowKeysExist': 'The table already has at least one of the rows ({rowKeys}).',
  'row.addedByUser': '(added by a user)',
  'err.ECR-USR-0409.windowsSidTaken': 'SID {sid} is already linked to the account "{userName}".',
};

beforeEach(async () => {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () =>
      Promise.resolve(
        new Response(JSON.stringify({ languageCode: 'en', revision: 1, strings: Strings }), {
          status: 200,
          headers: { 'Content-Type': 'application/json', ETag: '"private-en-1"' },
        }),
      ),
    ),
  );

  await loadCatalog('en', 'private');
});

afterEach(() => {
  vi.unstubAllGlobals();
  localStorage.clear();
});

describe('problemText: сервер без каталогу — текст із каталогу клієнта', () => {
  it('503 databaseBusy: назва й подробиця мовою користувача, а не код і не українське речення', () => {
    const shown = problemText(
      new EcrApiError({
        title: 'ECR-SYS-0503',
        status: 503,
        errorCode: 'ECR-SYS-0503',
        correlationId: 'cid-1',
        extensions2: { messageKey: 'err.ECR-SYS-0503.databaseBusy', errorCode: 'ECR-SYS-0503' },
      }),
    );

    // ⛔ Mutation: remove the `title === errorCode` branch in titleOf — «ECR-SYS-0503».
    expect(shown.title).toBe('Database temporarily unavailable');
    // ⛔ Mutation: remove `catalogDetailOf` — `null`, the user gets no explanation of what to do.
    expect(shown.detail).toBe('The database is temporarily busy. Try again in a few seconds.');
    expect(shown.code).toBe('ECR-SYS-0503');
  });

  it('без `<messageKey>.title` — назва за `err.<код>`, підстановки — з розширень відповіді', () => {
    const shown = problemText(
      new EcrApiError({
        title: 'ECR-USR-0409',
        status: 409,
        errorCode: 'ECR-USR-0409',
        correlationId: 'cid-2',
        extensions2: { messageKey: 'err.ECR-USR-0409.windowsSidTaken', sid: 'S-1-5-21-1', userName: 'CORP\\petro' },
      }),
    );

    expect(shown.title).toBe('User name already in use');
    expect(shown.detail).toBe('SID S-1-5-21-1 is already linked to the account "CORP\\petro".');
  });

  it('sourcePeriodKey у підстановках — назва місяця, а не ключ 202601', () => {
    const shown = problemText(
      new EcrApiError({
        title: 'ECR-SUB-4221',
        status: 422,
        errorCode: 'ECR-SUB-4221',
        correlationId: 'cid-3',
        extensions2: {
          messageKey: 'err.ECR-SUB-4221.sourceMonthNotApproved',
          sourcePeriodKey: '202601',
          sourceProjectCode: 'HSE400_2026M',
        },
      }),
    );

    // ⛔ Mutation: remove `formatPeriodKey` in catalogDetailOf — «Month 202601 …».
    expect(shown.detail).toBe('Month January 2026 of HSE400_2026M is not approved.');
  });

  // Red before the fix: the first quarter and the year of a source were "January 2026".
  it.each([
    ['Monthly', 'January 2026'],
    ['Quarterly', 'Q1 2026'],
    ['Yearly', '2026'],
  ])('the period of a source is named by the kind of its project: %s', (periodKind, name) => {
    const messageKey = 'err.ECR-SUB-4221.sourceMonthNotApproved';
    expect(detailOf({ messageKey, sourcePeriodKey: '202601', sourceProjectCode: 'P7', periodKind })).toBe(`Month ${name} of P7 is not approved.`);
  });

  function detailOf(extensions2: Record<string, unknown>): string | null {
    const errorCode = String(extensions2['messageKey']).split('.')[1]!;
    return problemText(new EcrApiError({ title: errorCode, status: 409, errorCode, correlationId: 'cid-5', extensions2 })).detail;
  }

  // Red before the fix: '202601, 202603 … (+2)' and '{periods}' as the server never sends them to a person.
  it.each([
    ['Monthly', 'January 2026, March 2026 … (+2)'],
    ['Quarterly', 'Q1 2026, Q3 2026 … (+2)'],
    // The kind is not known: the numbers stay, as on the server.
    [undefined, '202601, 202603 … (+2)'],
  ])('a list of periods is named by the kind of the project: %s', (periodKind, periods) => {
    const messageKey = 'err.ECR-PRD-0409.openPeriods';
    expect(detailOf({ messageKey, projectCode: 'KPO', count: '4', periods: '202601, 202603 … (+2)', ...(periodKind ? { periodKind } : {}) }))
      .toBe(`Project KPO: periods not locked (4): ${periods}.`);
  });

  // G01-E5. Red before the fix: the sentence had '202603', and the number of the document although its key is known.
  it.each([
    ['Monthly', 'March 2026'],
    ['Quarterly', 'Q3 2026'],
    [undefined, '202603'],
  ])('one period and its document are named: %s', (periodKind, period) => {
    const messageKey = 'err.ECR-CALC-0422.resultsTooLarge';
    expect(detailOf({ messageKey, documentId: '7', documentKey: 'DOC-A', periodKey: '202603', ...(periodKind ? { periodKind } : {}) }))
      .toBe(`Document DOC-A for ${period}: too much.`);
  });

  // Red before the fix: the list is no text, so the sentence kept '{rowKeys}'.
  it('row keys sent as a list are named; of the keys nobody can read one is named and the others are counted', () => {
    const messageKey = 'err.ECR-ROW-0409.rowKeysExist';
    const opaque = (digit: string) => digit.repeat(32);
    expect(detailOf({ messageKey, rowKeys: ['LTD-A02', 'F_B12'] })).toBe('The table already has at least one of the rows (LTD-A02, F_B12).');
    expect(detailOf({ messageKey, rowKeys: ['LTD-A02', opaque('a'), opaque('b'), opaque('c')] })).toBe(
      'The table already has at least one of the rows (LTD-A02, (added by a user) … (+2)).',
    );
    expect(detailOf({ messageKey, rowKeys: Array.from({ length: 23 }, (_, i) => `R${String(i + 1)}`) })).toContain('R19, R20 … (+3)');
  });

  it('ключа немає й у клієнта — лишається код і жодного `⟦…⟧`', () => {
    const shown = problemText(
      new EcrApiError({
        title: 'ECR-X-0500',
        status: 500,
        errorCode: 'ECR-X-0500',
        correlationId: 'cid-3',
        extensions2: { messageKey: 'err.ECR-X-0500.unknown' },
      }),
    );

    expect(shown.title).toBe('ECR-X-0500');
    expect(shown.detail).toBeNull();
  });

  it('подробиця, яку сервер уже локалізував, не підміняється', () => {
    const shown = problemText(
      new EcrApiError({
        title: 'User name already in use',
        status: 409,
        errorCode: 'ECR-USR-0409',
        correlationId: 'cid-4',
        detail: 'Already localized by the server.',
        extensions2: { messageKey: 'err.ECR-USR-0409.windowsSidTaken', sid: 'S-1-5-21-1', userName: 'x' },
      }),
    );

    expect(shown.title).toBe('User name already in use');
    expect(shown.detail).toBe('Already localized by the server.');
  });
});
