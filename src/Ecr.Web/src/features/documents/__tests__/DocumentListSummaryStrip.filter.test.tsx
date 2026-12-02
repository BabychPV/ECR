import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, useLocation } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DocumentListSummaryStrip } from '@/features/documents/DocumentListSummaryStrip';
import { DocumentsPage } from '@/pages/DocumentsPage';
import { testTheme } from '@/test/render';

/**
 * Клікабельні лічильники смуги над переліком (`BE-09b`).
 *
 * ⚠ Перевіряється АДРЕСА ЗАПИТУ переліку, а не лише `aria-pressed`: кнопка,
 * яка підсвічується, але не доносить `state` до сервера, виглядає робочою і
 * мовчки показує весь перелік.
 *
 * ⚠ Рядки — ключами в `⟦…⟧`: каталогу в цьому тесті немає.
 */

const base = { createdAt: '2026-01-01T00:00:00Z', projectId: 1, sheetCount: 1, sheetStates: {} };
const Row = { ...base, id: 1, businessKey: 'DOC-0001', hasLateEdits: false };

const Summary = { draft: 7, submitted: 3, approved: 12, rejected: 0, withIssues: 4 };

const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

/** Адреси запитів переліку (без `/summary`). */
const listed: string[] = [];
const summaries: string[] = [];

function mockFetch(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/api/v1/documents/summary')) {
        summaries.push(url);
        return json(Summary);
      }

      // Варіанти фільтра «Version» - не запит переліку (у `listed` не потрапляє).
      if (url.includes('/api/v1/documents/years')) return json({ years: [] });
      if (url.includes('/api/v1/documents/template-versions')) return json({ items: [], withoutVersionCount: 0 });

      if (url.includes('/api/v1/documents')) {
        listed.push(url);
        return json({ items: [Row], nextCursor: null, totalCount: 1 });
      }

      if (url.includes('/api/v1/projects')) {
        return json({ items: [], nextCursor: null, totalCount: 0 });
      }

      return json(null);
    }),
  );
}

let search = '';
function LocationSpy(): null {
  search = useLocation().search;
  return null;
}

function show(path: string): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={[path]}>
        <LocationSpy />
        <QueryClientProvider client={client}>
          <DocumentsPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

const lastListed = (): URLSearchParams => new URLSearchParams(listed.at(-1)?.split('?')[1] ?? '');
const urlState = (): string | null => new URLSearchParams(search).get('state');

afterEach(() => {
  vi.unstubAllGlobals();
  listed.length = 0;
  summaries.length = 0;
  search = '';
});

const Slow = 120_000;
const Find = 45_000;

const strip = (): Promise<HTMLElement> =>
  screen.findByRole('group', { name: '⟦documents.summaryLabel⟧' }, { timeout: Find });

const counter = async (state: 'Draft' | 'Submitted' | 'Approved' | 'Rejected'): Promise<HTMLElement> =>
  within(await strip()).getByRole('button', { name: new RegExp(`status\\.sheet\\.${state}`) });

describe('DocumentListSummaryStrip: лічильник — фільтр стану (BE-09b)', () => {
  it(
    '✎ UAT-recalc-ux: «частково подано» — лічильник, коли такі є, і фільтр state=PartlySubmitted у запиті',
    async () => {
      mockFetch();
      Object.assign(Summary, { partlySubmitted: 2 });
      try {
        show('/?periodKey=202601');

        const partly = within(await strip()).getByRole('button', { name: /documents\.statePartlySubmitted/ });
        expect(partly.textContent).toContain('2');
        fireEvent.click(partly);

        await waitFor(() => expect(lastListed().get('state')).toBe('PartlySubmitted'), { timeout: Find });
        const field = screen.getByRole('combobox', { name: '⟦documents.state⟧' }) as HTMLSelectElement;
        expect(field.value).toBe('PartlySubmitted');
      } finally {
        Reflect.deleteProperty(Summary, 'partlySubmitted');
      }
    },
    Slow,
  );

  it(
    'B147: «без погодження» — плитка з числом noApproval, клік ставить state=NoApproval в адресу, запит і поле фільтра',
    async () => {
      mockFetch();
      Object.assign(Summary, { noApproval: 5 });
      try {
        show('/?year=2026');

        const tile = within(await strip()).getByRole('button', { name: /workflow\.noApproval/ });
        expect(tile.getAttribute('data-summary-counter')).toBe('noApproval');
        expect(tile.textContent).toContain('5');
        // Нейтральна: стан не проблема (KIT §1 п.3).
        expect(tile.hasAttribute('data-summary-tone')).toBe(false);
        fireEvent.click(tile);

        await waitFor(() => expect(lastListed().get('state')).toBe('NoApproval'), { timeout: Find });
        expect(lastListed().get('year')).toBe('2026');
        expect(urlState()).toBe('NoApproval');
        expect(tile.getAttribute('aria-pressed')).toBe('true');
        const field = screen.getByRole('combobox', { name: '⟦documents.state⟧' }) as HTMLSelectElement;
        expect(field.value).toBe('NoApproval');
      } finally {
        Reflect.deleteProperty(Summary, 'noApproval');
      }
    },
    Slow,
  );

  it(
    'B147: без документів «без погодження» плитки немає; активний фільтр NoApproval лишає її і при нулі',
    async () => {
      mockFetch();
      show('/?year=2026');
      const group = await strip();
      expect(group.querySelector('[data-summary-counter="noApproval"]')).toBeNull();

      cleanup();
      show('/?year=2026&state=NoApproval');
      const tile = within(await strip()).getByRole('button', { name: /workflow\.noApproval/ });
      expect(tile.getAttribute('aria-pressed')).toBe('true');
      expect(tile.textContent).toContain('0');
    },
    Slow,
  );

  it(
    'B147: фільтр стану має варіант «без погодження» — вибір ставить state=NoApproval в адресу і в запит',
    async () => {
      mockFetch();
      show('/?year=2026');

      const field = (await screen.findByRole('combobox', { name: '⟦documents.state⟧' }, { timeout: Find })) as HTMLSelectElement;
      const option = [...field.options].find((item) => item.value === 'NoApproval');
      expect(option?.textContent).toBe('⟦workflow.noApproval⟧');

      fireEvent.change(field, { target: { value: 'NoApproval' } });

      await waitFor(() => expect(urlState()).toBe('NoApproval'), { timeout: Find });
      await waitFor(() => expect(lastListed().get('state')).toBe('NoApproval'), { timeout: Find });
      expect(field.value).toBe('NoApproval');
    },
    Slow,
  );

  it(
    'B147: адреса з state=NoApproval (посилання колезі) — фільтр і запит її беруть, а не гублять як невідому',
    async () => {
      mockFetch();
      show('/?year=2026&state=NoApproval');

      await waitFor(() => expect(lastListed().get('state')).toBe('NoApproval'), { timeout: Find });
      const field = (await screen.findByRole('combobox', { name: '⟦documents.state⟧' }, { timeout: Find })) as HTMLSelectElement;
      expect(field.value).toBe('NoApproval');
    },
    Slow,
  );

  it(
    'клік на лічильник ставить state в адресу і в запит, позначає його aria-pressed і лишає на ньому фокус',
    async () => {
      mockFetch();
      show('/?periodKey=202601&cursor=abc');

      const draft = await counter('Draft');
      expect(draft.tagName).toBe('BUTTON');
      expect(draft.getAttribute('aria-pressed')).toBe('false');

      draft.focus();
      fireEvent.click(draft);

      await waitFor(() => expect(lastListed().get('state')).toBe('Draft'), { timeout: Find });
      // ✎ Projects/Documents 08.11: перелік лише за рік — стара адреса з місяцем дає рік, а не periodKey.
      expect(lastListed().get('year')).toBe('2026');
      expect(lastListed().has('periodKey')).toBe(false);
      expect(lastListed().has('cursor')).toBe(false);
      expect(urlState()).toBe('Draft');

      // Той самий вузол: смуга не перемонтовується на час запиту.
      const pressed = await counter('Draft');
      expect(pressed).toBe(draft);
      expect(pressed.getAttribute('aria-pressed')).toBe('true');
      expect(pressed.getAttribute('data-summary-active')).toBe('true');
      expect(document.activeElement).toBe(pressed);

      // Одне джерело правди: фільтр над переліком показує те саме.
      const field = screen.getByRole('combobox', { name: '⟦documents.state⟧' }) as HTMLSelectElement;
      expect(field.value).toBe('Draft');
    },
    Slow,
  );

  it(
    'повторний клік на активний лічильник знімає фільтр — з адреси і з запиту',
    async () => {
      mockFetch();
      show('/?periodKey=202601&state=Submitted');

      const submitted = await counter('Submitted');
      expect(submitted.getAttribute('aria-pressed')).toBe('true');
      await waitFor(() => expect(lastListed().get('state')).toBe('Submitted'), { timeout: Find });

      fireEvent.click(submitted);

      await waitFor(() => expect(urlState()).toBeNull(), { timeout: Find });
      await waitFor(() => expect(lastListed().has('state')).toBe(false), { timeout: Find });
      expect(new URLSearchParams(search).get('periodKey')).toBe('202601');
      expect((await counter('Submitted')).getAttribute('aria-pressed')).toBe('false');
    },
    Slow,
  );

  it(
    'клік на інший лічильник перемикає стан, активний завжди один',
    async () => {
      mockFetch();
      show('/?periodKey=202601&state=Draft');

      fireEvent.click(await counter('Approved'));

      await waitFor(() => expect(urlState()).toBe('Approved'), { timeout: Find });
      const buttons = within(await strip()).getAllByRole('button');
      expect(buttons.filter((button) => button.getAttribute('aria-pressed') === 'true')).toEqual([
        await counter('Approved'),
      ]);
    },
    Slow,
  );

  it(
    'вибір у фільтрі позначає відповідний лічильник — смуга читає ту саму адресу',
    async () => {
      mockFetch();
      show('/?periodKey=202601');

      await counter('Draft');
      const field = await screen.findByRole('combobox', { name: '⟦documents.state⟧' }, { timeout: Find });
      fireEvent.change(field, { target: { value: 'Approved' } });

      await waitFor(async () => expect((await counter('Approved')).getAttribute('aria-pressed')).toBe('true'), {
        timeout: Find,
      });
      expect((await counter('Draft')).getAttribute('aria-pressed')).toBe('false');
    },
    Slow,
  );

  it(
    '«з проблемами» — не стан, тож не кнопка; кнопок рівно стільки, скільки лічильників стану',
    async () => {
      mockFetch();
      show('/?periodKey=202601');

      const group = await strip();

      expect(within(group).getAllByRole('button')).toHaveLength(3);
      const issues = group.querySelector('[data-summary-counter="withIssues"]');
      expect(issues?.tagName).toBe('DIV');
      expect(issues?.hasAttribute('aria-pressed')).toBe(false);
    },
    Slow,
  );

  it(
    'активний фільтр Rejected лишає лічильник на смузі і при нулі — без кольору, щоб його було чим зняти',
    async () => {
      mockFetch();
      show('/?periodKey=202601&state=Rejected');

      const rejected = await counter('Rejected');

      expect(rejected.getAttribute('aria-pressed')).toBe('true');
      expect(rejected.textContent).toContain('0');
      expect(rejected.hasAttribute('data-summary-tone')).toBe(false);
    },
    Slow,
  );

  it(
    'Period clarity: без місяця («All months») — лічильники ЗА РІК, і state іде в запит разом із year',
    async () => {
      mockFetch();
      show('/?state=Draft&year=2026');

      await screen.findByRole('table', {}, { timeout: Find });
      await strip();

      // ⛔ Мутація «зведення лише за місяць» (старий `enabled: periodKey !== null`) лишає тут смугу порожньою.
      const yearSummary = summaries.map((url) => new URLSearchParams(url.split('?')[1] ?? ''));
      expect(yearSummary.some((q) => q.get('year') === '2026' && !q.has('periodKey'))).toBe(true);

      const lists = listed.map((url) => new URLSearchParams(url.split('?')[1] ?? ''));
      expect(lists.some((q) => q.get('state') === 'Draft' && q.get('year') === '2026' && !q.has('periodKey'))).toBe(true);

      // Клік по лічильнику за рік — той самий фільтр стану, у запиті — рік.
      fireEvent.click(await counter('Approved'));
      await waitFor(() => expect(lastListed().get('state')).toBe('Approved'));
      expect(lastListed().get('year')).toBe('2026');
    },
    Slow,
  );

  it(
    'без періоду смуга не малює кнопок, навіть коли зведення вже лежить у кеші',
    () => {
      /*
       * ⚠ Сторожить явну перевірку `periodKey` у самій смузі, а не лише
       * `enabled` запиту: дані під ключем без періоду можуть з'явитися повз
       * запит (кеш, префетч), і тоді кнопка ставила б `state`, на який сервер
       * відповідає `422`.
       */
      const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
      client.setQueryData(['documents', 'summary', null], Summary);
      const setState = vi.fn();

      render(
        <MantineProvider theme={testTheme}>
          <QueryClientProvider client={client}>
            <DocumentListSummaryStrip periodKey={null} filters={{ state: null, setState }} />
          </QueryClientProvider>
        </MantineProvider>,
      );

      expect(screen.queryAllByRole('button')).toHaveLength(0);
      expect(document.querySelector('[data-summary-counter]')).toBeNull();
    },
  );
});

/**
 * Y7-02: смуга лічильників рахує за ТИМ САМИМ проєктом, що й таблиця під нею.
 *
 * ⛔ Мутаційний доказ: прибери `projectId` з `documentListSummary` (`documents/api.ts`) — у запиті немає
 * `projectId=5`, перший тест червоніє.
 */
describe('DocumentListSummaryStrip: фільтр проєкту (Y7-02)', () => {
  function showStrip(projectId: number | null): void {
    mockFetch();

    render(
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <DocumentListSummaryStrip periodKey={202601} filters={{ state: null, setState: vi.fn(), projectId }} />
        </QueryClientProvider>
      </MantineProvider>,
    );
  }

  const queryOf = (): URLSearchParams => new URLSearchParams(summaries[0]?.split('?')[1] ?? '');

  it('обраний проєкт іде в запит зведення', async () => {
    showStrip(5);
    await strip();

    expect(summaries).toHaveLength(1);
    expect(queryOf().get('periodKey')).toBe('202601');
    expect(queryOf().get('projectId')).toBe('5');
  });

  it('без проєкту параметра немає', async () => {
    showStrip(null);
    await strip();

    expect(queryOf().has('projectId')).toBe(false);
  });
});
