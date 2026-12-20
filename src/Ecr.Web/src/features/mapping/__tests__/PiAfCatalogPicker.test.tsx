import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { CreateMappingModal } from '@/features/mapping/CreateMappingModal';
import { testTheme } from '@/test/render';

/**
 * Name picker from the PI AF catalog for the mapping form (`ФВ-13.13`).
 *
 * ⛔ What exactly is checked, and why none of this is visible on screen:
 *  1. **Right.** There is no button without `Integration.Manage` — the same right the
 *     server requires on `GET /data-sources/{id}/catalog`.
 *  2. **Lazy loading.** Expanding an item reads the children BY ITS OWN
 *     path. Without `path` the server returns the roots, and the expanded node would show
 *     itself — on screen this looks like a strange hierarchy in the source, not like a
 *     client defect.
 *  3. **`503`/`502` — a SOURCE state, not a form error.** Under the path field such a
 *     failure reads as "you entered the wrong thing", and it cannot be fixed in the field.
 *  4. **Selecting an attribute** completes the job: it puts the path into the field and
 *     closes the window. A catalog that shows but does not fill in does nothing.
 *
 * ⚠ Paths in the fixtures are deliberately without backslashes (`Plant/Unit1`): in
 * real AF they do have backslashes, but here the PASSING of the path
 * there and back is checked, not its form — and escaping backslashes in a test literal
 * would breed its own class of errors that the product does not have.
 */

/** Root element of the hierarchy. */
const Unit1 = {
  code: 'Unit1',
  displayName: 'Unit 1',
  path: 'Plant/Unit1',
  kind: 'Element',
  dataType: 'Element',
  unitSymbol: null,
};

/** The second root — arrives only in the second page. */
const Unit2 = {
  code: 'Unit2',
  displayName: 'Unit 2',
  path: 'Plant/Unit2',
  kind: 'Element',
  dataType: 'Element',
  unitSymbol: null,
};

/** Child element of the first node. */
const Boiler = {
  code: 'Boiler',
  displayName: 'Boiler A',
  path: 'Plant/Unit1/Boiler',
  kind: 'Element',
  dataType: 'Element',
  unitSymbol: null,
};

/** Attribute of the first node — a leaf node, the one that actually gets mapped. */
const Co2 = {
  code: 'CO2',
  displayName: 'CO2 flow',
  path: 'Plant/Unit1|CO2',
  kind: 'Attribute',
  dataType: 'Float64',
  unitSymbol: 't/h',
};

/** Parameters with which the client requested the catalog. */
interface CatalogCall {
  readonly path: string | null;
  readonly search: string | null;
  readonly cursor: string | null;
  readonly limit: string | null;
}

const calls: CatalogCall[] = [];
let meCalls = 0;

/** What the server returns for a catalog request; set by each test separately. */
let respond: (url: URL) => Response = () => page([]);

function json(body: unknown, status: number): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });
}

/** Catalog page in the contract shape. */
function page(items: readonly unknown[], nextCursor: string | null = null): Response {
  return json({ items, nextCursor }, 200);
}

/** Failure sentence localized by the server — shown only via `messageKey`. */
const OutageDetail = 'Data source "PI-MAIN" is unavailable, so its catalog could not be read.';

/**
 * `503` in the form `ExceptionHandlingMiddleware` returns it.
 *
 * ⚠ The codes here are from `ErrorCodes.cs` (`SourceUnavailable`), not invented:
 * `ClientErrorCodeTests` reads the tests too.
 */
function outage(status: number, errorCode: string): Response {
  return json(
    {
      title: 'Source unavailable',
      status,
      detail: OutageDetail,
      errorCode,
      correlationId: 'cid-test',
      messageKey: 'err.ECR-INT-0503.catalogUnavailable',
      code: 'PI-MAIN',
      timeoutSeconds: 10,
    },
    status,
  );
}

const DataSourceId = 7;

function stubFetch(permissions: readonly string[]): void {
  calls.length = 0;
  meCalls = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: string) => {
      const url = new URL(String(input), 'http://localhost');

      if (url.pathname === '/api/v1/me') {
        meCalls += 1;

        return json(
          { userId: 1, userName: 'tester', language: 'en', permissions, isSimulation: false },
          200,
        );
      }

      if (url.pathname === `/api/v1/data-sources/${DataSourceId}/catalog`) {
        calls.push({
          path: url.searchParams.get('path'),
          search: url.searchParams.get('search'),
          cursor: url.searchParams.get('cursor'),
          limit: url.searchParams.get('limit'),
        });

        return respond(url);
      }

      return json({ id: 1 }, 200);
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <CreateMappingModal
          sourceEntityId={5}
          dataSourceId={DataSourceId}
          opened
          onClose={() => {}}
          onCreated={() => {}}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** The catalog is not loaded in tests — `t()` returns the key in brackets. */
const OpenLabel = '⟦mapping.catalogOpen⟧';
const ExpandLabel = '⟦mapping.catalogExpand⟧';
const MoreLabel = '⟦mapping.catalogMore⟧';
const RetryLabel = '⟦common.retry⟧';
const SearchLabel = '⟦mapping.catalogSearch⟧';
const SearchApplyLabel = '⟦mapping.catalogSearchApply⟧';
const FieldLabel = '⟦mapping.createField⟧';

/** Lets React Query apply the responses already received. */
async function settle(): Promise<void> {
  await act(async () => {
    await new Promise((resolve) => {
      setTimeout(resolve, 0);
    });
  });
}

async function openCatalog(): Promise<void> {
  fireEvent.click(await screen.findByRole('button', { name: OpenLabel }));
}

/** Expands the first tree item. */
function expandFirst(): void {
  fireEvent.click(screen.getAllByRole('button', { name: ExpandLabel })[0] as HTMLElement);
}

beforeEach(() => {
  respond = () => page([]);
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('Каталог PI AF у формі мапінгу (ФВ-13.13)', () => {
  it('кнопка каталогу є з правом Integration.Manage і зникає без нього', async () => {
    stubFetch(['Integration.Manage']);
    show();

    // A profile with the right — the button is found exactly after it arrives.
    expect(await screen.findByRole('button', { name: OpenLabel })).toBeDefined();

    cleanup();
    stubFetch([]);
    show();

    // ⛔ The same path and the same delay as in the case above: the profile
    // has arrived and been applied. So the absence of the button is not a race but a check
    // of the right. The "right is not checked" mutation draws the button even BEFORE the profile, and
    // this line turns red.
    await waitFor(() => {
      expect(meCalls).toBe(1);
    });
    await settle();

    expect(screen.queryByRole('button', { name: OpenLabel })).toBeNull();
  });

  it('розгортання елемента читає дочірні САМЕ його шляхом', async () => {
    stubFetch(['Integration.Manage']);

    respond = (url) => {
      const path = url.searchParams.get('path');

      if (path === null) return page([Unit1]);
      if (path === Unit1.path) return page([Boiler, Co2]);

      return page([]);
    };

    show();
    await openCatalog();

    expect(await screen.findByText('Unit 1')).toBeDefined();

    // The first request is the root level: without `path` and with an explicit page limit.
    expect(calls[0]?.path).toBeNull();
    expect(calls[0]?.limit).toBe('50');

    expandFirst();

    // ⛔ Mutation proof: if the expansion does not pass `path`, the server
    // returns the roots, and neither "Boiler A" nor "CO2 flow" will appear here.
    expect(await screen.findByText('Boiler A')).toBeDefined();
    expect(screen.getByText('CO2 flow')).toBeDefined();
    expect(calls.map((call) => call.path)).toContain(Unit1.path);
  });

  it('атрибут показаний з одиницею джерела', async () => {
    stubFetch(['Integration.Manage']);
    respond = (url) => (url.searchParams.get('path') === null ? page([Unit1]) : page([Co2]));

    show();
    await openCatalog();
    await screen.findByText('Unit 1');
    expandFirst();

    await screen.findByText('CO2 flow');

    // ⚠ The source unit is what a silent change at the integration boundary is caught by
    // (`ECR-INT-0422`); it must be seen BEFORE the mapping is created.
    expect(screen.getByText('t/h')).toBeDefined();
  });

  it('вибір атрибута підставляє шлях у форму і закриває каталог', async () => {
    stubFetch(['Integration.Manage']);
    respond = (url) => (url.searchParams.get('path') === null ? page([Unit1]) : page([Co2]));

    show();
    await openCatalog();
    await screen.findByText('Unit 1');
    expandFirst();

    fireEvent.click(await screen.findByRole('button', { name: 'CO2 flow' }));

    // ⛔ Mutation proof: a catalog that shows but does not fill in leaves the field
    // empty — and the person types the path by hand anyway.
    await waitFor(() => {
      expect((screen.getByLabelText(FieldLabel) as HTMLInputElement).value).toBe(Co2.path);
    });

    await waitFor(() => {
      expect(screen.queryByLabelText(SearchLabel)).toBeNull();
    });
  });

  it('503 — стан «джерело не відповідає», а не помилка під полем форми', async () => {
    stubFetch(['Integration.Manage']);
    respond = () => outage(503, 'ECR-INT-0503');

    show();
    await openCatalog();

    // ⛔ Mutation proof: a source failure is shown as a SEPARATE catalog state.
    await waitFor(() => {
      expect(document.querySelector('[data-catalog-state="unavailable"]')).not.toBeNull();
    });

    // The reason is named by the server — it is localized (`messageKey`).
    expect(screen.getByText(OutageDetail)).toBeDefined();

    // ⛔ And NOT under the source path field: the cause is not in it, and it cannot be fixed
    // in the field. The "show as a form error" mutation puts `aria-invalid` on the field
    // and an error description — both lines turn red.
    // ⚠ Precisely `'false'`, not an absent attribute: Mantine always sets
    // `aria-invalid`, and "no attribute" never happens here —
    // the VALUE must be checked. There is no error description at all
    // (`aria-describedby` appears together with it).
    const field = screen.getByLabelText(FieldLabel);
    expect(field.getAttribute('aria-invalid')).toBe('false');
    expect(field.getAttribute('aria-describedby')).toBeNull();

    // The rest of the interface is alive: search is available, the mapping form is not blocked.
    expect((screen.getByLabelText(SearchLabel) as HTMLInputElement).disabled).toBe(false);

    const before = calls.length;
    fireEvent.click(screen.getByRole('button', { name: RetryLabel }));

    await waitFor(() => {
      expect(calls.length).toBeGreaterThan(before);
    });
  });

  it('502 — та сама подача: джерело відмовило в автентифікації', async () => {
    stubFetch(['Integration.Manage']);
    respond = () => outage(502, 'ECR-INT-0502');

    show();
    await openCatalog();

    await waitFor(() => {
      expect(document.querySelector('[data-catalog-state="unavailable"]')).not.toBeNull();
    });

    expect(screen.getByRole('button', { name: RetryLabel })).toBeDefined();
    expect(screen.getByLabelText(FieldLabel).getAttribute('aria-invalid')).toBe('false');
  });

  it('курсор дочитує наступну сторінку рівня, не гублячи попередню', async () => {
    stubFetch(['Integration.Manage']);

    respond = (url) =>
      url.searchParams.get('cursor') === null ? page([Unit1], '50') : page([Unit2]);

    show();
    await openCatalog();
    await screen.findByText('Unit 1');

    fireEvent.click(screen.getByRole('button', { name: MoreLabel }));

    expect(await screen.findByText('Unit 2')).toBeDefined();
    expect(screen.getByText('Unit 1')).toBeDefined();
    expect(calls.map((call) => call.cursor)).toContain('50');
  });

  it('пошук іде на сервер параметром search', async () => {
    stubFetch(['Integration.Manage']);

    respond = (url) => (url.searchParams.get('search') === 'CO2' ? page([Co2]) : page([Unit1]));

    show();
    await openCatalog();
    await screen.findByText('Unit 1');

    fireEvent.change(screen.getByLabelText(SearchLabel), { target: { value: 'CO2' } });
    fireEvent.click(screen.getByRole('button', { name: SearchApplyLabel }));

    expect(await screen.findByText('CO2 flow')).toBeDefined();
    expect(calls.map((call) => call.search)).toContain('CO2');
  });

  it('порожній результат пошуку відрізняється від порожнього каталогу (L10)', async () => {
    stubFetch(['Integration.Manage']);
    respond = (url) => (url.searchParams.get('search') === null ? page([Unit1]) : page([]));

    show();
    await openCatalog();
    await screen.findByText('Unit 1');

    fireEvent.change(screen.getByLabelText(SearchLabel), { target: { value: 'нема' } });
    fireEvent.click(screen.getByRole('button', { name: SearchApplyLabel }));

    await waitFor(() => {
      expect(document.querySelector('[data-catalog-state="search-empty"]')).not.toBeNull();
    });

    // ⚠ "The filter found nothing" offers an action — clear the filter; "the catalog is empty"
    // has none, because there is nothing to clear.
    expect(document.querySelector('[data-catalog-state="empty"]')).toBeNull();

    fireEvent.click(screen.getByRole('button', { name: '⟦mapping.catalogSearchClear⟧' }));

    expect(await screen.findByText('Unit 1')).toBeDefined();
  });

  it('порожній каталог пояснює, чому порожньо (L10)', async () => {
    stubFetch(['Integration.Manage']);
    respond = () => page([]);

    show();
    await openCatalog();

    await waitFor(() => {
      expect(document.querySelector('[data-catalog-state="empty"]')).not.toBeNull();
    });

    expect(screen.getByText('⟦mapping.catalogEmptyHint⟧')).toBeDefined();
  });

  it('каталог закритий за замовчуванням і нічого не читає (L2)', async () => {
    stubFetch(['Integration.Manage']);
    show();

    await screen.findByRole('button', { name: OpenLabel });
    await settle();

    // ⛔ A request to a FOREIGN system with a 10 s timeout is not made until the window
    // is open: otherwise every opening of the mapping form would poke PI.
    expect(calls).toHaveLength(0);
    expect(screen.queryByLabelText(SearchLabel)).toBeNull();
  });
});
