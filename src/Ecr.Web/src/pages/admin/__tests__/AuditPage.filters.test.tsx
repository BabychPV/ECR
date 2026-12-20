import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { AuditPage } from '@/pages/admin/AuditPage';
import { cellChangesQuery, isSingleCell, structureChangesQuery } from '@/features/audit/api';
import { testTheme } from '@/test/render';

/**
 * `BE-03`: audit log filters reach the server.
 *
 * ⛔ The subject of the check is EXACTLY THE REQUEST ADDRESS, not how the fields look. A filter that
 * is drawn on screen and did not make it into the request looks like it works: the list
 * just does not change, and that reads as «there are no such changes». Exactly this class of
 * defect was already caught on `DocumentsPage` (`useUrlParamsSetter`): the field accumulated
 * a value, but no request saw it.
 */
/*
 * ⚠ Exactly one row, not an empty page: on an empty one `AsyncBoundary`
 * shows the «nothing found» state WITHOUT a table, and the test would wait for `table`
 * until the timeout - failing for a completely different reason than it checks.
 */
const page = {
  items: [
    {
      changedAt: '2026-01-05T10:00:00Z',
      changedByUserId: 41,
      columnDefId: 11,
      documentId: 7,
      isLateEdit: false,
      newValue: '2',
      oldValue: '1',
      origin: 'Import',
      periodKey: 202601,
      rowKey: 'R1',
    },
  ],
  nextCursor: null,
  totalCount: null,
};

/** Log addresses the client actually requested. */
function mockFetch(): string[] {
  const seen: string[] = [];

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/api/v1/audit/cells')) {
        seen.push(url);

        return new Response(JSON.stringify(page), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      if (url.includes('/api/v1/me')) {
        return new Response(
          JSON.stringify({
            denies: [],
            grants: {},
            isSimulation: false,
            language: 'en',
            mustChangePassword: false,
            permissions: [],
            simulatedForUserId: null,
            userId: 1,
            userName: 'tester',
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }

      return new Response(JSON.stringify(null), { status: 200 });
    }),
  );

  return seen;
}

function show(search: string): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={[`/admin/audit${search}`]}>
        <QueryClientProvider client={client}>
          <AuditPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

const SlowEnvTimeout = 400_000;

describe('cellChangesQuery — рядок запиту журналу', () => {
  it('несе вікно завжди, а решту — лише коли задано', () => {
    const query = new URLSearchParams(cellChangesQuery({ from: '2026-01-01', to: '2026-01-08' }));

    // ⚠ The boundary travels as instants, not dates: the server compares `ChangedAt` with
    // UTC instants. Equality alone proves nothing here about the lost
    // day - that is done by the separate `describe` below.
    expect(query.get('from')).toBe(new Date(2026, 0, 1).toISOString());
    expect(query.get('to')).toBe(new Date(2026, 0, 9).toISOString());

    /*
     * ⛔ Empty filters are NOT sent at all. The server treats `?rowKey=` as a
     * missing filter, but an address with empty tails accumulates them and becomes
     * unreadable - and it is exactly what a person sends to a colleague.
     */
    expect(query.has('rowKey')).toBe(false);
    expect(query.has('author')).toBe(false);
    expect(query.has('origin')).toBe(false);
    expect(query.has('documentId')).toBe(false);

    // ⚠ `lateOnly=false` is absent too: a boolean defaults to `false` anyway,
    // and the parameter in the URL would look like a deliberately chosen filter.
    expect(query.has('lateOnly')).toBe(false);
  });

  it('кодує ключ рядка, а не обриває адресу на ньому', () => {
    /*
     * ⛔ `#` in a URL starts a fragment - everything after it does NOT go to the server. That is exactly
     * what `smoke.ps1` failed on at step 17 (a background job identifier with
     * `#`), while the sixteen steps before it passed. `RowKey` is arbitrary
     * text from a template, so the same defect arrives here by the same path.
     */
    const query = cellChangesQuery({
      from: '2026-01-01',
      to: '2026-01-08',
      documentId: 7,
      rowKey: 'R#1&2',
      columnDefId: 11,
    });

    expect(query).toContain('rowKey=R%231%262');
    expect(new URLSearchParams(query).get('rowKey')).toBe('R#1&2');
  });

  it('повна адреса комірки впізнається, неповна — ні', () => {
    const window = { from: '2026-01-01', to: '2026-01-08' };

    // ⚠ An access boundary, not cosmetics: for a full address the server accepts
    // `Document.View` and a 13-month window, for any incomplete one - not.
    expect(isSingleCell({ ...window, documentId: 7, rowKey: 'R1', columnDefId: 11 })).toBe(true);
    expect(isSingleCell({ ...window, documentId: 7, rowKey: 'R1' })).toBe(false);
    expect(isSingleCell({ ...window, documentId: 7, columnDefId: 11 })).toBe(false);
    expect(isSingleCell({ ...window, rowKey: 'R1', columnDefId: 11 })).toBe(false);

    // An empty string is NOT a row key: the field has just been cleared.
    expect(isSingleCell({ ...window, documentId: 7, rowKey: '', columnDefId: 11 })).toBe(false);
  });
});

describe('AuditPage: фільтри з адреси доїжджають до сервера', () => {
  it(
    'author, origin, lateOnly і адреса комірки потрапляють у запит',
    async () => {
      const seen = mockFetch();
      show(
        '?from=2026-01-01&to=2026-01-08&documentId=7'
          + '&rowKey=R1&columnDefId=11&author=41&origin=Import&lateOnly=true',
      );

      await screen.findByRole('table', {}, { timeout: SlowEnvTimeout });

      expect(seen.length).toBeGreaterThan(0);
      const query = new URLSearchParams(seen[0]!.split('?')[1]);

      // ⛔ Mutation: remove `params.set('author', …)` in `cellChangesQuery` -
      // exactly this line fails, not «the table is empty».
      expect(query.get('author')).toBe('41');
      expect(query.get('origin')).toBe('Import');
      expect(query.get('lateOnly')).toBe('true');
      expect(query.get('rowKey')).toBe('R1');
      expect(query.get('columnDefId')).toBe('11');
      expect(query.get('documentId')).toBe('7');

      // ⛔ The window stays MANDATORY in every request: the table
      // is partitioned by `ChangedAt`, and a request without bounds would go through all
      // partitions. This is not an optimization - it is «the server is busy».
      expect(query.get('from')).toBe(new Date(2026, 0, 1).toISOString());
      expect(query.get('to')).toBe(new Date(2026, 0, 9).toISOString());
    },
    SlowEnvTimeout,
  );

  it(
    'без фільтрів у адресі запит несе лише вікно й розмір сторінки',
    async () => {
      const seen = mockFetch();
      show('?from=2026-01-01&to=2026-01-08');

      await screen.findByRole('table', {}, { timeout: SlowEnvTimeout });

      const query = new URLSearchParams(seen[0]!.split('?')[1]);

      expect([...query.keys()].sort()).toStrictEqual(['from', 'limit', 'to']);
    },
    SlowEnvTimeout,
  );
});

/**
 * `U-20`: the log never showed TODAY's changes.
 *
 * ⛔ What it was. The default window is `from = today−7`, `to = today`, and
 * the client sent these dates as is. The server compares `ChangedAt < @to`, so
 * `to = 2026-09-23` meant «up to midnight at which the 23rd had only just started» -
 * the whole current day dropped out. The screen showed «No changes in this window»
 * with three rows in `aud.CellChange` at 17:19–17:20 of that same day. The same
 * request with `to=2026-09-24` returned all three.
 *
 * ⛔ Why this is the worst kind of failure: the log is looked at first of all TODAY
 * («who just changed this»), and it answered «there were no changes» - i.e. a falsehood,
 * with no sign that anything was wrong.
 *
 * ⛔ **Mutation proof.** Put `windowEnd` back to `instant(value, 0)` -
 * and both `describe`s below go red on `toBeLessThan(to)`: the change at 17:19
 * ends up outside the window that the person typed inclusive of this day.
 */
describe('U-20: вікно, що закінчується сьогоднішньою датою, включає сьогоднішні зміни', () => {
  /** A date from `<input type="date">` for a moment in the browser time zone. */
  function dateField(at: Date): string {
    return [
      String(at.getFullYear()),
      String(at.getMonth() + 1).padStart(2, '0'),
      String(at.getDate()).padStart(2, '0'),
    ].join('-');
  }

  /** The same comparison as in `AuditReader`: `ChangedAt >= @from AND ChangedAt < @to`. */
  function covers(query: string, changedAt: Date): boolean {
    const params = new URLSearchParams(query);
    const from = Date.parse(params.get('from') ?? '');
    const to = Date.parse(params.get('to') ?? '');

    expect(Number.isNaN(from)).toBe(false);
    expect(Number.isNaN(to)).toBe(false);

    return changedAt.getTime() >= from && changedAt.getTime() < to;
  }

  // Exactly the case from the stand: changes at 17:19–17:20 of the day on which
  // the default window ends.
  const today = new Date(2026, 8, 23, 17, 20, 0);
  const changedAt = new Date(2026, 8, 23, 17, 19, 0);
  const to = dateField(today);
  const from = dateField(new Date(2026, 8, 16));

  it('журнал комірок бачить зміну, зроблену сьогодні', () => {
    const query = cellChangesQuery({ from, to });

    expect(covers(query, changedAt)).toBe(true);

    // ⛔ And the boundary does NOT go further than one day: a change of tomorrow morning is not
    // in the window. Without this line «plus a day» could be replaced
    // with «plus a year» and the test would stay green.
    expect(covers(query, new Date(2026, 8, 24, 0, 1, 0))).toBe(false);
  });

  it('початок вікна не втрачає перших годин першої доби', () => {
    /*
     * ⚠ The mirror side of the same defect. The bare date `2026-09-16` was read
     * by the server as UTC MIDNIGHT; in the UTC+3 zone that is 03:00 local, so a change at
     * 00:30 of the first day of the window also dropped out. Now both boundaries are local
     * midnight, in the same zone in which `Timestamp` prints `changedAt`.
     */
    expect(covers(cellChangesQuery({ from, to }), new Date(2026, 8, 16, 0, 30, 0))).toBe(true);
    expect(covers(cellChangesQuery({ from, to }), new Date(2026, 8, 15, 23, 30, 0))).toBe(false);
  });

  it('вкладка структурних змін має ту саму межу, а не свою', () => {
    /*
     * ⛔ Two tabs of one screen share ONE pair of dates. Fixing only
     * the cell log would mean one tab tells the truth and the neighboring one does not,
     * and the discrepancy between them would be read as a fact about the data.
     */
    expect(covers(structureChangesQuery({ from, to }), changedAt)).toBe(true);
    expect(covers(structureChangesQuery({ from, to }), new Date(2026, 8, 24, 0, 1, 0))).toBe(false);
  });

  it('готову миттєвість ISO не зсуває вдруге', () => {
    /*
     * ⚠ The history of ONE cell and the end-to-end tests send not a date but an
     * instant. Adding a day to it would shift their window a day
     * forward - i.e. break them in the same way that the screen is being fixed here.
     */
    const query = new URLSearchParams(
      cellChangesQuery({ from: '2026-09-16T00:00:00.000Z', to: '2026-09-23T17:20:00.000Z' }),
    );

    expect(query.get('from')).toBe('2026-09-16T00:00:00.000Z');
    expect(query.get('to')).toBe('2026-09-23T17:20:00.000Z');
  });
});
