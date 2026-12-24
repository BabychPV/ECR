import { useEffect, useRef, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { createMemoryRouter, Link, RouterProvider } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { AppLayout } from '@/app/AppLayout';
import { formatDocumentTitle } from '@/app/useRouteTransitionFocus';
import { routes } from '@/app/routes';
import { routeTransitionClassName, routeTransitionEnterClassName } from '@/app/motionTokens';

/**
 * `useRouteTransitionFocus` (`PR nav-arch #7`, директива B6/D):
 * `document.title` з ланцюжка breadcrumbs, резервний фокус на `<main>` (лише
 * коли сторінка не забрала фокус сама), CSS-перехід контейнера `<Outlet/>`
 * повністю вимкнений під `prefers-reduced-motion`.
 *
 * Мутаційна перевірка (RED → GREEN, вручну, перед комітом):
 * 1. Перевірку `prefersReducedMotion()` у `useRouteTransitionFocus.ts`
 *    тимчасово інвертовано (`if (!prefersReducedMotion()) return;`) — RED:
 *    «prefers-reduced-motion вимикає клас переходу ПОВНІСТЮ» впав (клас
 *    з'явився в дереві, коли рух мав бути вимкнений), а «...коли рух
 *    УВІМКНЕНО, клас з'являється» лишився зеленим (протилежний бік того
 *    самого твердження) — саме той парний доказ, що ловить і зняття
 *    перевірки, і її інверсію.
 * 2. Резервний фокус (`!main.contains(document.activeElement)`) тимчасово
 *    прибрано (`main.focus()` викликається БЕЗУМОВНО) — RED: «фокус
 *    сторінки з власним заголовком НЕ перебивається резервом» впав (фокус
 *    опинився на `<main>` замість заголовка сторінки).
 * Обидва рази відновлено оригінальний код — GREEN.
 */
const MeResponse = {
  userId: 1,
  userName: 'tester',
  language: 'en',
  permissions: [],
  isSimulation: false,
  mustChangePassword: false,
};

function jsonResponse(body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'Content-Type': 'application/json' },
  });
}

function stubFetch(strings: Record<string, string> = {}): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes('/api/v1/me')) return jsonResponse(MeResponse);
      if (url.includes('/ui-strings/')) {
        return jsonResponse({ languageCode: 'en', revision: 1, strings });
      }
      return jsonResponse(null);
    }),
  );
}

/** Домашня сторінка — простий вміст, без власного керування фокусом. */
function HomePage(): JSX.Element {
  return (
    <div data-testid="home-page">
      <Link to="/a">до А</Link>
    </div>
  );
}

/**
 * Сторінка з ВЛАСНИМ керуванням фокусом (той самий ідіом, що й
 * `PageHeader.tsx`) — саме те, що реальні 24 листові маршрути вже роблять:
 * резервний фокус нижче НЕ повинен перебивати це.
 */
function OwnHeadingPage(): JSX.Element {
  const heading = useRef<HTMLHeadingElement>(null);

  useEffect(() => {
    heading.current?.focus();
  }, []);

  return (
    <h2 ref={heading} tabIndex={-1} data-testid="own-heading">
      Сторінка А
    </h2>
  );
}

/** Сторінка БЕЗ власного керування фокусом — резервний фокус має спрацювати. */
function PlainPage(): JSX.Element {
  return <div data-testid="plain-page">Сторінка Б</div>;
}

function renderApp(): { router: ReturnType<typeof createMemoryRouter> } {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const router = createMemoryRouter(
    [
      {
        path: '/',
        element: <AppLayout />,
        children: [
          { index: true, element: <HomePage />, handle: { labelKey: 'home.label' } },
          { path: 'a', element: <OwnHeadingPage />, handle: { labelKey: 'a.label' } },
          { path: 'b', element: <PlainPage />, handle: { labelKey: 'b.label' } },
          { path: 'help/:lang/:section', element: <PlainPage />, handle: { labelKey: 'help.title' } },
        ],
      },
    ],
    { initialEntries: ['/'] },
  );

  render(
    <MantineProvider theme={theme}>
      <QueryClientProvider client={client}>
        <RouterProvider router={router} />
      </QueryClientProvider>
    </MantineProvider>,
  );

  return { router };
}

/** Підміняє `matchMedia` для `(prefers-reduced-motion: reduce)`. */
function mockReducedMotion(reduced: boolean): void {
  vi.stubGlobal(
    'matchMedia',
    vi.fn((query: string) => ({
      matches: query.includes('prefers-reduced-motion') ? reduced : false,
      media: query,
      onchange: null,
      addEventListener: () => {},
      removeEventListener: () => {},
      addListener: () => {},
      removeListener: () => {},
      dispatchEvent: () => false,
    })),
  );
}

describe('formatDocumentTitle — та сама крихта, що й <Breadcrumbs/> (не друге джерело)', () => {
  it('порожній ланцюжок — лише назва застосунку', () => {
    expect(formatDocumentTitle([])).toBe('ECR');
  });

  it('крихти йдуть від НАЙГЛИБШОЇ до кореня, розділені " · ", із суфіксом ECR', () => {
    const chain = [{ text: 'Шаблони' }, { text: 'TPL1' }, { text: 'Версія 3.2' }];
    expect(formatDocumentTitle(chain)).toBe('Версія 3.2 · TPL1 · Шаблони · ECR');
  });

  it('крихти, що ще резолвяться (text: null), пропускаються, а не показуються як порожнеча', () => {
    const chain = [{ text: 'Шаблони' }, { text: null }];
    expect(formatDocumentTitle(chain)).toBe('Шаблони · ECR');
  });

  it('T1-15: позначений ключ каталогу ⟦…⟧ у заголовок вкладки не потрапляє', () => {
    expect(formatDocumentTitle([{ text: '⟦nav.security⟧' }])).toBe('ECR');
    expect(formatDocumentTitle([{ text: 'Шаблони' }, { text: '⟦nav.security⟧' }])).toBe('Шаблони · ECR');
  });

  it('B178: сусідні однакові крихти (документ не знайдено → загальна назва) — одна частина, не «Documents · Documents»', () => {
    expect(formatDocumentTitle([{ text: 'Documents' }, { text: 'Documents' }])).toBe('Documents · ECR');
    // Однакові, але НЕ сусідні частини лишаються: прибирається лише повтор поспіль.
    expect(formatDocumentTitle([{ text: 'A' }, { text: 'B' }, { text: 'A' }])).toBe('A · B · A · ECR');
    // Пропущена частина (null) між однаковими не робить їх «несусідніми» в заголовку.
    expect(formatDocumentTitle([{ text: 'Documents' }, { text: null }, { text: 'Documents' }])).toBe('Documents · ECR');
  });
});

describe('useRouteTransitionFocus: document.title (PR nav-arch #7)', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('оновлюється при вході на маршрут і знову — при переході на інший', async () => {
    stubFetch({ 'home.label': 'Home', 'a.label': 'Page A' });
    const { router } = renderApp();

    await screen.findByTestId('home-page');
    expect(document.title).toBe('Home · ECR');

    await act(async () => {
      await router.navigate('/a');
    });

    expect(document.title).toBe('Page A · ECR');
  });

  it('T1-15 (в): без рядків каталогу заголовок вкладки не містить ⟦ключа⟧', async () => {
    stubFetch();
    renderApp();

    await screen.findByTestId('home-page');
    expect(document.title).toBe('ECR');
  });
});

describe('useRouteTransitionFocus: заголовок вкладки документа (fx-live-b70-meds)', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('документ дочитався ПІСЛЯ рендера каркаса — заголовок вкладки бере його ключ, а не лишається «Documents · ECR»', async () => {
    stubFetch({ 'docs.label': 'Documents', 'doc.label': 'Document' });
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const router = createMemoryRouter(
      [
        {
          path: '/',
          element: <AppLayout />,
          children: [
            { path: 'documents', element: <PlainPage />, handle: { labelKey: 'docs.label' } },
            {
              path: 'documents/:id',
              element: <PlainPage />,
              handle: { labelKey: 'doc.label', crumb: { ancestorIds: [], resolveParam: 'id', resolveWith: 'documentKey' } },
            },
          ],
        },
      ],
      { initialEntries: ['/documents/5'] },
    );
    render(
      <MantineProvider theme={theme}>
        <QueryClientProvider client={client}>
          <RouterProvider router={router} />
        </QueryClientProvider>
      </MantineProvider>,
    );
    await screen.findByTestId('plain-page');

    await act(async () => {
      client.setQueryData(['document', 5, 202601], { businessKey: 'LAND-TEST · P1-V9-0001' });
    });

    expect(document.title).toBe('LAND-TEST · P1-V9-0001 · ECR');
  });
});

describe('useRouteTransitionFocus: document.title документа — назва документа, не аркуша (fx-live-b72-meds AC-4)', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('реальний document.title на /documents/:id: назва документа першою, далі місяць, без ключа й без «Documents», і суфікс ECR', async () => {
    stubFetch({ 'doc.label': 'Document' });
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['document', 5, 202609], {
      businessKey: 'P1-V9-0001',
      nameL10n: { values: { en: 'LAND-TEST-ALL-METHODOLOGIES' } },
    });
    client.setQueryData(['document-tables', 5, 202609], [
      {
        allowsDynamicRows: false,
        copyOrdinal: 1,
        isCopyable: false,
        maxDynamicRows: null,
        sheetCode: 'A',
        sheetDefId: 1,
        sheetNameL10n: { values: { en: 'Stationary Equipment' } },
        sheetOrdinal: 1,
        tableCode: 'TA',
        tableDefId: 1,
        tableInstanceId: 101,
        tableNameL10n: { values: { en: 'Table of Stationary Equipment' } },
        tableOrdinal: 1,
      },
    ]);
    const router = createMemoryRouter(
      [
        {
          path: '/',
          element: <AppLayout />,
          children: [{ path: 'documents/:id', element: <PlainPage />, handle: routes.documentDetail.handle }],
        },
      ],
      { initialEntries: ['/documents/5?periodKey=202609'] },
    );
    render(
      <MantineProvider theme={theme}>
        <QueryClientProvider client={client}>
          <RouterProvider router={router} />
        </QueryClientProvider>
      </MantineProvider>,
    );
    await screen.findByTestId('plain-page');

    expect(document.title.startsWith('LAND-TEST-ALL-METHODOLOGIES · ')).toBe(true);
    // ?periodKey= у адресі — місяць названо; ?sheet= немає — аркуш не названо; ключ документа в заголовок вкладки не йде.
    expect(document.title).toContain('2026');
    expect(document.title).not.toContain('Stationary Equipment');
    expect(document.title).not.toContain('P1-V9-0001');
    expect(document.title.endsWith(' · ECR')).toBe(true);
  });

  const sheetsOf = (name: string) => [
    {
      allowsDynamicRows: false, copyOrdinal: 1, isCopyable: false, maxDynamicRows: null, sheetCode: 'A', sheetDefId: 1,
      sheetNameL10n: { values: { en: name } }, sheetOrdinal: 1, tableCode: 'TA', tableDefId: 1, tableInstanceId: 101,
      tableNameL10n: { values: { en: 'T' } }, tableOrdinal: 1,
    },
  ];

  function mountDocument(client: QueryClient, url: string, route: 'detail' | 'results'): void {
    const doc = route === 'detail' ? routes.documentDetail : routes.documentResults;
    const router = createMemoryRouter(
      [
        {
          path: '/',
          element: <AppLayout />,
          children: [
            { path: 'documents/:id', element: <PlainPage />, handle: routes.documentDetail.handle },
            { path: 'documents/:id/results', element: <PlainPage />, handle: doc.handle },
          ],
        },
      ],
      { initialEntries: [url] },
    );
    render(
      <MantineProvider theme={theme}>
        <QueryClientProvider client={client}>
          <RouterProvider router={router} />
        </QueryClientProvider>
      </MantineProvider>,
    );
  }

  it('fx-tab-title: вибраний аркуш іде після назви документа, потім місяць, потім ECR', async () => {
    stubFetch({ 'doc.label': 'Document' });
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['document', 5, 202609], { businessKey: 'K-5', periodKind: 'Monthly', nameL10n: { values: { en: 'Air' } } });
    client.setQueryData(['document-tables', 5, 202609], sheetsOf('Stationary'));
    mountDocument(client, '/documents/5?periodKey=202609&sheet=A', 'detail');
    await screen.findByTestId('plain-page');

    expect(document.title).toMatch(/^Air · Stationary · .*2026 · ECR$/);
  });

  it('fx-tab-title: назва ще не дочитана — ключ документа в заголовок не блимає, а потім з\'являється назва', async () => {
    stubFetch({ 'doc.label': 'Document' });
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    mountDocument(client, '/documents/5?periodKey=202609', 'detail');
    await screen.findByTestId('plain-page');
    expect(document.title).not.toContain('K-5');

    await act(async () => {
      client.setQueryData(['document', 5, 202609], { businessKey: 'K-5', periodKind: 'Monthly', nameL10n: { values: { en: 'Air' } } });
    });
    expect(document.title.startsWith('Air')).toBe(true);
    expect(document.title).not.toContain('K-5');
  });

  it('fx-tab-title: перейменований документ і зміна аркуша в адресі — без перезавантаження', async () => {
    stubFetch({ 'doc.label': 'Document' });
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['document', 5, 202609], { businessKey: 'K-5', periodKind: 'Monthly', nameL10n: { values: { en: 'Air' } } });
    client.setQueryData(['document-tables', 5, 202609], sheetsOf('Stationary'));
    mountDocument(client, '/documents/5?periodKey=202609&sheet=A', 'detail');
    await screen.findByTestId('plain-page');
    expect(document.title.startsWith('Air · Stationary')).toBe(true);

    await act(async () => {
      client.setQueryData(['document', 5, 202609], { businessKey: 'K-5', periodKind: 'Monthly', nameL10n: { values: { en: 'Water' } } });
    });
    expect(document.title.startsWith('Water · Stationary')).toBe(true);
  });

  it('fx-tab-title: сторінка результатів документа — «Назва · Results · ECR»', async () => {
    stubFetch({ 'calcResults.title': 'Results' });
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['document', 5, 202609], { businessKey: 'K-5', periodKind: 'Monthly', nameL10n: { values: { en: 'Air' } } });
    mountDocument(client, '/documents/5/results?periodKey=202609', 'results');
    await screen.findByTestId('plain-page');

    expect(document.title).toBe('Air · Results · ECR');
  });
});

describe('useRouteTransitionFocus: резервний фокус на <main> (PR nav-arch #7)', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('маршрут БЕЗ власного керування фокусом — фокус переходить на <main>', async () => {
    stubFetch();
    const { router } = renderApp();

    await screen.findByTestId('home-page');

    await act(async () => {
      await router.navigate('/b');
    });

    await screen.findByTestId('plain-page');
    expect(document.activeElement).toBe(document.getElementById('main-content'));
  });

  it('маршрут із ВЛАСНИМ керуванням фокусом (ідіом PageHeader) — резерв НЕ перебиває його', async () => {
    stubFetch();
    const { router } = renderApp();

    await screen.findByTestId('home-page');

    await act(async () => {
      await router.navigate('/a');
    });

    const heading = await screen.findByTestId('own-heading');
    expect(document.activeElement).toBe(heading);
    expect(document.activeElement).not.toBe(document.getElementById('main-content'));
  });

  it('зміна ЛИШЕ query-рядка (той самий pathname) не рухає фокус — не переривати дію користувача', async () => {
    stubFetch();
    const { router } = renderApp();

    await screen.findByTestId('home-page');

    await act(async () => {
      await router.navigate('/b');
    });
    await screen.findByTestId('plain-page');

    const main = document.getElementById('main-content');
    expect(document.activeElement).toBe(main);

    // Свідомо переносимо фокус ЗІ <main> — те, що фільтр таблиці (стан у
    // `searchParams`, директива B5) реально робить: користувач друкує в полі.
    const probe = document.createElement('input');
    document.body.appendChild(probe);
    probe.focus();
    expect(document.activeElement).toBe(probe);

    await act(async () => {
      await router.navigate('/b?x=1');
    });

    // ⛔ Резерв не мав спрацювати вдруге: pathname («/b») не змінився, лише
    // query-рядок — фокус лишається де був, а не стрибає назад на <main>.
    expect(document.activeElement).toBe(probe);

    probe.remove();
  });
});

describe('useRouteTransitionFocus: prefers-reduced-motion вимикає перехід ПОВНІСТЮ (PR nav-arch #7)', () => {
  afterEach(() => {
    vi.unstubAllGlobals();
  });

  it('рух УВІМКНЕНО (matchMedia matches: false) — клас переходу з\'являється на навігації', async () => {
    mockReducedMotion(false);
    stubFetch();
    const { router } = renderApp();

    await screen.findByTestId('home-page');
    const container = document.querySelector(`.${routeTransitionClassName}`);
    expect(container).not.toBeNull();
    expect(container?.classList.contains(routeTransitionEnterClassName)).toBe(false);

    await act(async () => {
      await router.navigate('/a');
    });
    await screen.findByTestId('own-heading');

    expect(container?.classList.contains(routeTransitionEnterClassName)).toBe(true);
  });

  it('prefers-reduced-motion: reduce (matchMedia matches: true) — клас переходу НІКОЛИ не додається', async () => {
    mockReducedMotion(true);
    stubFetch();
    const { router } = renderApp();

    await screen.findByTestId('home-page');
    const container = document.querySelector(`.${routeTransitionClassName}`);
    expect(container).not.toBeNull();

    await act(async () => {
      await router.navigate('/a');
    });
    await screen.findByTestId('own-heading');

    // ⛔ Не «коротша» анімація — клас узагалі відсутній: рух вимкнено
    // ПОВНІСТЮ, як прямо вимагає директива, а не лише прискорено.
    expect(container?.classList.contains(routeTransitionEnterClassName)).toBe(false);

    await act(async () => {
      await router.navigate('/b');
    });
    await screen.findByTestId('plain-page');

    expect(container?.classList.contains(routeTransitionEnterClassName)).toBe(false);
  });

  it('перехід між розділами довідки (/help/…) — без фейду й без фокуса на <main>: сторінка не блимає', async () => {
    mockReducedMotion(false);
    stubFetch();
    const { router } = renderApp();

    await screen.findByTestId('home-page');
    const container = document.querySelector(`.${routeTransitionClassName}`);
    await act(async () => {
      await router.navigate('/help/en/index');
    });
    await screen.findByTestId('plain-page');
    // Вхід у довідку з іншого екрана — звичайний перехід.
    expect(container?.classList.contains(routeTransitionEnterClassName)).toBe(true);
    container?.classList.remove(routeTransitionEnterClassName);

    const link = document.createElement('a');
    link.href = '#';
    document.body.append(link);
    link.focus();
    await act(async () => {
      await router.navigate('/help/en/04-dokument');
    });

    expect(container?.classList.contains(routeTransitionEnterClassName)).toBe(false);
    expect(document.activeElement).toBe(link);
    link.remove();
  });
});
