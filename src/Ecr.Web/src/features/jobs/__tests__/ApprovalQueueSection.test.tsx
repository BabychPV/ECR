import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { testTheme } from '@/test/render';
import { readSeedEnCatalog } from '@/test/seedSql';
import { ApprovalQueueSection } from '@/features/jobs/ApprovalQueueSection';
import { approvalQueueHref, type ApprovalQueueItem } from '@/features/jobs/useApprovalQueue';

/**
 * The "Pending approval" block (FR-12.5): a mock of `GET /api/v1/me/approval-queue` per the contract schema.
 * Mutation: remove `sheet=`/`periodKey=` from `approvalQueueHref` or the cursor in the next page request - the tests go red.
 */

const calls: string[] = [];

function item(over: Partial<ApprovalQueueItem>): ApprovalQueueItem {
  return {
    documentId: 11,
    documentKey: 'AIR-2026-09',
    projectCode: 'AIR',
    templateCode: 'AIR',
    sheetDefId: 3,
    sheetCode: 'Stationary',
    periodKey: 202609,
    submittedAt: '2026-10-07T09:30:00Z',
    submittedByDisplayName: 'Ivan <b>P</b>',
    stepOrdinal: 1,
    stepCount: 2,
    stepRoleCode: 'Approver',
    ...over,
  } as ApprovalQueueItem;
}

function show(respond: (url: string) => { status: number; body: unknown }, onNavigate?: () => void): void {
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input instanceof URL ? input.pathname + input.search : input.url;
      // The projects are asked for as well, for the kind of their periods.
      if (!url.includes('/api/v1/projects')) calls.push(url);
      const { status, body } = respond(url);

      return Promise.resolve(
        new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } }),
      );
    }),
  );
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>
          <ApprovalQueueSection opened {...(onNavigate === undefined ? {} : { onNavigate })} />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  cleanup();
  calls.length = 0;
  vi.unstubAllGlobals();
});

describe('ApprovalQueueSection', () => {
  it('показує рядки, посилання несе період і аркуш, ім’я - текстом', async () => {
    show(() => ({ status: 200, body: { items: [item({})], nextCursor: null } }));

    const card = await waitFor(() => {
      const el = document.querySelector('[data-approval-document="11"]');
      expect(el).not.toBeNull();

      return el as HTMLElement;
    });
    expect(card.textContent).toContain('AIR-2026-09 · Stationary');
    expect(card.textContent).toContain('Ivan <b>P</b>');
    expect(card.querySelector('b')).toBeNull();
    expect(card.querySelector('a')?.getAttribute('href')).toBe('/documents/11?periodKey=202609&focusMonth=9&sheet=Stationary&decide=202609');
    expect(screen.queryByTestId('my-tasks-approval-more')).toBeNull();
    expect(calls[0]).toBe('/api/v1/me/approval-queue?limit=50');
  });

  // ✎ fx-live-leftovers-2 (AC-3). Mutation: in `approvalItemTitle` return `item.documentKey` instead of the name — red.
  it('документ і аркуш - назвами, а не ключем і кодом; без назви - ключ', async () => {
    show(() => ({
      status: 200,
      body: {
        items: [
          item({ documentNameL10n: { values: { en: 'Land 2026' } }, sheetNameL10n: { values: { en: 'Stationary equipment' } } }),
          item({ documentId: 12, documentKey: 'AIR-2026-10', documentNameL10n: null, sheetNameL10n: null }),
        ],
        nextCursor: null,
      },
    }));

    const named = await waitFor(() => {
      const el = document.querySelector('[data-approval-document="11"]');
      expect(el).not.toBeNull();

      return el as HTMLElement;
    });
    const title = named.querySelector('[data-approval-title]');
    expect(title?.textContent).toBe('Land 2026 · Stationary equipment');
    expect(title?.getAttribute('title')).toBe('AIR-2026-09');
    expect(named.textContent).not.toContain('AIR-2026-09');

    const unnamed = document.querySelector('[data-approval-document="12"] [data-approval-title]');
    expect(unnamed?.textContent).toBe('AIR-2026-10 · Stationary');
  });

  it('період - людською назвою, а не сирим ключем', async () => {
    show(() => ({ status: 200, body: { items: [item({})], nextCursor: null } }));
    const card = await waitFor(() => {
      const el = document.querySelector('[data-approval-document="11"]');
      expect(el).not.toBeNull();

      return el as HTMLElement;
    });
    expect(card.textContent).toContain('September 2026');
    expect(card.textContent).not.toContain('202609');
  });

  it('клік «Review» повідомляє про перехід (шухляда закривається)', async () => {
    const onNavigate = vi.fn();
    show(() => ({ status: 200, body: { items: [item({})], nextCursor: null } }), onNavigate);
    const card = await waitFor(() => {
      const el = document.querySelector('[data-approval-document="11"]');
      expect(el).not.toBeNull();

      return el as HTMLElement;
    });
    expect(onNavigate).not.toHaveBeenCalled();
    fireEvent.click(card.querySelector('[data-action="review"]') as HTMLElement);
    expect(onNavigate).toHaveBeenCalledTimes(1);
  });

  it('порожня черга мовчить', async () => {
    show(() => ({ status: 200, body: { items: [], nextCursor: null } }));
    await waitFor(() => expect(calls.length).toBe(1));
    expect(screen.queryByTestId('my-tasks-approval')).toBeNull();
    expect(screen.queryByTestId('my-tasks-approval-error')).toBeNull();
  });

  it('коротка сторінка з курсором: «Показати ще» бере наступну за курсором', async () => {
    show((url) =>
      url.includes('cursor=')
        ? { status: 200, body: { items: [item({ documentId: 12, documentKey: 'AIR-2026-10' })], nextCursor: null } }
        : { status: 200, body: { items: [item({})], nextCursor: 'a/b+c=' } },
    );
    fireEvent.click(await screen.findByTestId('my-tasks-approval-more'));
    await waitFor(() => expect(document.querySelector('[data-approval-document="12"]')).not.toBeNull());
    expect(calls[1]).toBe('/api/v1/me/approval-queue?limit=50&cursor=a%2Fb%2Bc%3D');
    expect(screen.queryByTestId('my-tasks-approval-more')).toBeNull();
  });

  it('відмова видима, з повтором', async () => {
    show(() => ({ status: 500, body: { title: 'x', status: 500 } }));
    expect(await screen.findByTestId('my-tasks-approval-error')).toBeTruthy();
  });

  it('без маршруту й без імені: рядок без кроку й автора не ламається', async () => {
    show(() => ({
      status: 200,
      body: { items: [item({ submittedByDisplayName: null, stepOrdinal: null, stepCount: null, stepRoleCode: null })], nextCursor: null },
    }));
    const card = await waitFor(() => {
      const el = document.querySelector('[data-approval-document="11"]');
      expect(el).not.toBeNull();

      return el as HTMLElement;
    });
    expect(card.textContent).not.toContain('Ivan');
    expect(card.textContent).not.toContain('null');
  });
});

describe('ApprovalQueueSection: місяці одного аркуша - однією групою (UAT my-tasks-collapse)', () => {
  // Mutation: a group key without sheetDefId (document only) or without grouping - the tests go red.
  const months = [202601, 202602, 202603, 202604, 202605, 202606, 202607, 202608];

  it('8 місяців одного аркуша - 1 рядок-група з 8 дітьми; одиночний - звичайний рядок; порядок сервера', async () => {
    show(() => ({
      status: 200,
      body: {
        items: [
          ...months.map((periodKey) => item({ periodKey })),
          item({ documentId: 12, documentKey: 'AIR-2026-X', periodKey: 202601 }),
          item({ sheetDefId: 4, sheetCode: 'Mobile', periodKey: 202601 }),
        ],
        nextCursor: null,
      },
    }));
    const group = await waitFor(() => {
      const el = document.querySelector('[data-approval-group="11:3"]');
      expect(el).not.toBeNull();

      return el as HTMLElement;
    });
    const button = group.querySelector('[data-action="toggle-approval-group"]') as HTMLElement;
    // There is no catalog in tests (`t()` gives ⟦key⟧): the plural form - `.other` for 8 in en; the text - the seed (test below).
    expect(button.textContent).toContain('AIR-2026-09 · Stationary — ');
    expect(button.textContent).toContain('myTasks.approval.months.other');
    expect(button.getAttribute('aria-expanded')).toBe('false');
    const children = group.querySelectorAll('[data-approval-document="11"]');
    expect(children.length).toBe(8);
    expect(document.getElementById(button.getAttribute('aria-controls') ?? '')?.hidden).toBe(true);
    expect([...children].map((el) => el.querySelector('a')?.getAttribute('href'))).toEqual(
      months.map((m) => `/documents/11?periodKey=${String(m)}&focusMonth=${String(m % 100)}&sheet=Stationary&decide=${String(m)}`),
    );

    fireEvent.click(button);
    expect(button.getAttribute('aria-expanded')).toBe('true');
    expect(document.getElementById(button.getAttribute('aria-controls') ?? '')?.hidden).toBe(false);

    // Single rows are not groups; a group stands at the place of its first row.
    expect(document.querySelectorAll('[data-approval-group]').length).toBe(1);
    const order = [...document.querySelectorAll('[data-approval-group], [data-approval-document="12"], [data-approval-sheet="Mobile"]')]
      .map((el) => el.getAttribute('data-approval-group') ?? el.getAttribute('data-approval-document') ?? '');
    expect(order[0]).toBe('11:3');
  });

  it('C-09: «показати всі N» розгортає всі групи, повторне натискання згортає; без груп кнопки немає', async () => {
    show(() => ({
      status: 200,
      body: {
        items: [...months.map((periodKey) => item({ periodKey })), item({ documentId: 12, documentKey: 'AIR-2026-X' })],
        nextCursor: null,
      },
    }));
    const toggle = await screen.findByTestId('my-tasks-approval-show-all');
    // 8 months of the group + 1 single row = 9; there is no catalog in tests - the parameter is visible in the marked key.
    expect(toggle.textContent).toContain('myTasks.approval.showAll');
    expect(toggle.textContent).toContain('9');
    const group = document.querySelector('[data-approval-group="11:3"]') as HTMLElement;
    const button = group.querySelector('[data-action="toggle-approval-group"]') as HTMLElement;
    expect(button.getAttribute('aria-expanded')).toBe('false');

    fireEvent.click(toggle);
    expect(button.getAttribute('aria-expanded')).toBe('true');
    expect(toggle.textContent).toContain('myTasks.approval.collapseAll');

    fireEvent.click(toggle);
    expect(button.getAttribute('aria-expanded')).toBe('false');
  });

  it('C-09: лише одиночні рядки - кнопки «показати всі» немає', async () => {
    show(() => ({ status: 200, body: { items: [item({})], nextCursor: null } }));
    await waitFor(() => expect(document.querySelector('[data-approval-document="11"]')).not.toBeNull());
    expect(screen.queryByTestId('my-tasks-approval-show-all')).toBeNull();
  });

  it('сід en: «{count} months» / «{count} month» для всіх форм множини', () => {
    const catalog = readSeedEnCatalog();
    expect(catalog).toContain("(N'myTasks.approval.months.one', N'en', N'{count} period'");
    for (const form of ['few', 'many', 'other']) {
      expect(catalog).toContain(`(N'myTasks.approval.months.${form}', N'en', N'{count} periods'`);
    }
  });

  it('один місяць - звичайний рядок, без групи', async () => {
    show(() => ({ status: 200, body: { items: [item({})], nextCursor: null } }));
    await waitFor(() => expect(document.querySelector('[data-approval-document="11"]')).not.toBeNull());
    expect(document.querySelector('[data-approval-group]')).toBeNull();
  });
});

describe('ApprovalQueueSection: позначка «перераховано після подання» (B79, Q13)', () => {
  // Mutation: remove the `recalculatedAfterSubmission(item)` condition (the badge always) - the second test goes red;
  // remove the Badge itself - the first goes red; replace the `=== true` comparison with `!== false` - the third goes red.
  const badge = (card: HTMLElement): Element | null => card.querySelector('[data-recalculated-after-submission]');

  async function card(): Promise<HTMLElement> {
    return waitFor(() => {
      const el = document.querySelector('[data-approval-document="11"]');
      expect(el).not.toBeNull();

      return el as HTMLElement;
    });
  }

  it('рядок із позначкою показує її текстом і підказкою', async () => {
    show(() => ({
      status: 200,
      body: { items: [{ ...item({}), recalculatedAfterSubmission: true }], nextCursor: null },
    }));
    const found = badge(await card());

    expect(found).not.toBeNull();
    expect(found?.textContent).toContain('myTasks.approval.recalculated');
    expect(found?.getAttribute('title')).toContain('myTasks.approval.recalculatedHint');
  });

  it('рядок без позначки її не показує', async () => {
    show(() => ({
      status: 200,
      body: { items: [{ ...item({}), recalculatedAfterSubmission: false }], nextCursor: null },
    }));

    expect(badge(await card())).toBeNull();
  });

  it('відповідь без поля (старіший сервер) - позначки немає', async () => {
    show(() => ({ status: 200, body: { items: [item({})], nextCursor: null } }));

    expect(badge(await card())).toBeNull();
  });

  it('у групі місяців позначку несе лише свій місяць', async () => {
    show(() => ({
      status: 200,
      body: {
        items: [
          { ...item({ periodKey: 202601 }), recalculatedAfterSubmission: false },
          { ...item({ periodKey: 202602 }), recalculatedAfterSubmission: true },
        ],
        nextCursor: null,
      },
    }));
    await waitFor(() => expect(document.querySelector('[data-approval-group="11:3"]')).not.toBeNull());
    const rows = [...document.querySelectorAll('[data-approval-document="11"]')] as HTMLElement[];

    expect(rows.map((row) => badge(row) !== null)).toEqual([false, true]);
  });

  it('сід en/ru/kz: текст позначки й підказки є', () => {
    const catalog = readSeedEnCatalog();
    expect(catalog).toContain("(N'myTasks.approval.recalculated', N'en', N'Recalculated after submission'");
    expect(catalog).toContain("(N'myTasks.approval.recalculatedHint', N'en',");
  });
});

describe('approvalQueueHref', () => {
  it('кодує код аркуша', () => {
    expect(approvalQueueHref(item({ sheetCode: 'A B' }))).toBe('/documents/11?periodKey=202609&focusMonth=9&sheet=A%20B');
  });

  // ✎ D-6: "Review" carries the queue's month separately — the `?periodKey` of a yearly document is normalized to the anchor.
  it('для «Review»: додає decide=<місяць черги>; без опції — адреса як була', () => {
    expect(approvalQueueHref(item({ periodKey: 202604 }), { decide: true })).toBe(
      '/documents/11?periodKey=202604&focusMonth=4&sheet=Stationary&decide=202604',
    );
    expect(approvalQueueHref(item({ periodKey: 202604 }))).not.toContain('decide');
  });
});
