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
