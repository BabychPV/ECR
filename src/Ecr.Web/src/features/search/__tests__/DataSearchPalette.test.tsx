import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import type { JSX } from 'react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, useLocation } from 'react-router-dom';
import { t } from '@/shared/i18n';
import { testTheme } from '@/test/render';
import { SearchLauncher } from '@/features/search/SearchLauncher';

/**
 * Command palette with data search (BE-19): states, groups, keyboard, focus.
 *
 * ⚠ Mounted through the real `SearchLauncher` — that is, together with the lazy
 * `import()` of the palette, not bypassing it.
 *
 * ⚠ Expected labels are taken by the same `t()` as in the component: there is no
 * catalog in the test, so both sides see `⟦key⟧`, and the test does not depend on
 * the translation.
 *
 * ⛔ The palette module is warmed up in `beforeAll`. Without it the FIRST test of the file
 * paid for the cold `import()` of the whole palette graph (`Modal`, `Combobox`,
 * `useRateLimitedSearch`…) within the default 1 s `findByRole('combobox')`.
 * Measured (2026-09-21): cold import — 180–260 ms at rest and 1608 ms under
 * load, i.e. longer than the whole `findBy*` budget; the full `npm test` under
 * load failed here 3 times out of 8, always on the first test and always with
 * «Unable to find role="combobox"». The warm-up does not bypass laziness: the palette
 * is still mounted through `lazy()` + `Suspense` of the real `SearchLauncher`,
 * the module is just already evaluated. That it is NOT evaluated before the first
 * opening is guarded by a separate `SearchLauncher.lazy.test.tsx`.
 */

beforeAll(async () => {
  await import('@/features/search/DataSearchPalette');
});

const original = globalThis.fetch;

afterEach(() => {
  cleanup();
  globalThis.fetch = original;
});

type Reply = () => Response | Promise<Response>;

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'Content-Type': 'application/json' },
  });
}

/** Replaces the network; returns requests to `/api/v1/search` in order of arrival. */
function serve(reply: Reply): { terms: () => string[] } {
  const terms: string[] = [];

  globalThis.fetch = vi.fn(async (input: RequestInfo | URL) => {
    const url = new URL(String(input), 'http://x');
    if (url.pathname === '/api/v1/search') terms.push(url.searchParams.get('q') ?? '');

    return reply();
  }) as typeof globalThis.fetch;

  return { terms: () => terms };
}

function Location(): JSX.Element {
  return <span data-testid="location">{useLocation().pathname}</span>;
}

function mount(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/admin/units']}>
          <SearchLauncher />
          <Location />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

async function openPalette(): Promise<{ user: ReturnType<typeof userEvent.setup>; input: HTMLElement }> {
  const user = userEvent.setup();
  await user.click(screen.getByRole('button', { name: t('search.open') }));
  const input = await screen.findByRole('combobox', { name: t('search.open') });
  await waitFor(() => expect(document.activeElement).toBe(input));

  return { user, input };
}

const Hits = [
  { kind: 'registry', id: 3, code: 'FUEL', title: 'Fuel types' },
  { kind: 'document', id: 42, code: 'DOC-42', title: 'Permit 2026' },
  { kind: 'template', id: 7, code: 'T-7', title: 'Emissions' },
  { kind: 'document', id: 43, code: 'DOC-43', title: 'Permit 2025' },
];

describe('палітра: пошук даних', () => {
  it('коротший за 2 символи запит — підказка, і в мережу нічого не йде', async () => {
    const net = serve(() => json(Hits));
    mount();
    const { user, input } = await openPalette();

    await user.type(input, 'a');

    expect(screen.getByRole('status').textContent).toBe(t('search.minLength', { min: 2 }));
    await new Promise((resolve) => setTimeout(resolve, 300));
    expect(net.terms()).toEqual([]);
  });

  it('ten matches are shown; an eleventh in the answer is not, and the palette says that there are more', async () => {
    const many = (count: number) => Array.from({ length: count }, (_, n) => ({ kind: 'document', id: n + 1, code: `DOC-${String(n + 1)}`, title: `Permit ${String(n + 1)}` }));
    serve(() => json(many(11)));
    mount();
    const { user, input } = await openPalette();

    await user.type(input, 'Permit');
    await waitFor(() => expect(document.querySelector('[data-list-part]')?.textContent).toContain('common.shownSoFar (shown=10)'));
    expect(screen.getAllByRole('option')).toHaveLength(10);

    globalThis.fetch = vi.fn(async () => json(many(10))) as typeof globalThis.fetch;
    await user.type(input, 's');
    await waitFor(() => expect(document.querySelector('[data-list-part]')).toBeNull());
    await waitFor(() => expect(screen.getAllByRole('option')).toHaveLength(10));
  });

  it('швидке введення дає ОДИН запит — останнім значенням (debounce)', async () => {
    const net = serve(() => json(Hits));
    mount();
    const { user, input } = await openPalette();

    await user.type(input, 'Permit');

    expect(await screen.findByRole('listbox')).toBeTruthy();
    await new Promise((resolve) => setTimeout(resolve, 300));
    expect(net.terms()).toEqual(['Permit']);
  });

  it('поки відповіді немає — стан завантаження', async () => {
    let release: (value: Response) => void = () => undefined;
    const net = serve(() => new Promise<Response>((resolve) => (release = resolve)));
    mount();
    const { user, input } = await openPalette();

    await user.type(input, 'Pe');

    // The request is already on the network, no response yet.
    await waitFor(() => expect(net.terms()).toEqual(['Pe']));
    expect(screen.getByRole('status').textContent).toBe(t('common.loading'));
    release(json([]));
    await waitFor(() => expect(screen.getByRole('status').textContent).toBe(t('search.empty')));
  });

  it('порожня відповідь — «нічого не знайдено»', async () => {
    serve(() => json([]));
    mount();
    const { user, input } = await openPalette();

    await user.type(input, 'zzz');

    await waitFor(() => expect(screen.getByRole('status').textContent).toBe(t('search.empty')));
    expect(screen.queryByRole('listbox')).toBeNull();
  });

  it('відмова сервера — помилка, а НЕ «нічого не знайдено»', async () => {
    serve(() => new Response('bad gateway', { status: 502 }));
    mount();
    const { user, input } = await openPalette();

    await user.type(input, 'Permit');

    expect(await screen.findByRole('alert')).toBeTruthy();
    expect(screen.getByRole('status').textContent).not.toContain(t('search.empty'));
    expect(screen.queryByRole('listbox')).toBeNull();
  });

  it('збіги згруповані за видом у сталому порядку; назва як є, код поруч', async () => {
    serve(() => json(Hits));
    mount();
    const { user, input } = await openPalette();

    await user.type(input, 'Pe');

    const list = await screen.findByRole('listbox');
    const groups = within(list).getAllByRole('group');
    expect(groups.map((group) => group.getAttribute('aria-labelledby') ?? '')).toHaveLength(3);
    expect(groups.map((group) => within(group).getAllByRole('option').length)).toEqual([2, 1, 1]);
    expect(
      screen.getByRole('group', { name: t('nav.documents') }).contains(
        screen.getByRole('option', { name: /Permit 2026/ }),
      ),
    ).toBe(true);
    expect(screen.getByRole('group', { name: t('nav.registries') })).toBeTruthy();

    const option = screen.getByRole('option', { name: /Emissions/ });
    expect(option.querySelector('[data-code-text]')?.textContent).toBe('T-7');
  });

  it('стрілки ведуть курсор, Enter відкриває обраний збіг', async () => {
    serve(() => json(Hits));
    mount();
    const { user, input } = await openPalette();

    await user.type(input, 'Pe');
    await screen.findByRole('listbox');

    const first = screen.getByRole('option', { name: /Permit 2026/ });
    expect(first.getAttribute('aria-selected')).toBe('true');
    expect(input.getAttribute('aria-activedescendant')).toBe(first.id);

    // Up from the first — to the last (registry), down from the last — to the first.
    await user.keyboard('{ArrowUp}');
    expect(screen.getByRole('option', { name: /Fuel types/ }).getAttribute('aria-selected')).toBe(
      'true',
    );
    await user.keyboard('{ArrowDown}');
    expect(first.getAttribute('aria-selected')).toBe('true');

    // Document, document → template.
    await user.keyboard('{ArrowDown}{ArrowDown}');
    const template = screen.getByRole('option', { name: /Emissions/ });
    expect(template.getAttribute('aria-selected')).toBe('true');
    expect(input.getAttribute('aria-activedescendant')).toBe(template.id);

    await user.keyboard('{Enter}');

    await waitFor(() => expect(screen.getByTestId('location').textContent).toBe('/admin/templates/7'));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });

  // a11y (WCAG 2.4.11): focus stays in the field, so the palette scrolls to the active
  // item — otherwise the down arrow moved the selection out of view.
  it('стрілка прокручує список до активного пункту', async () => {
    const scrolled: string[] = [];
    Object.defineProperty(HTMLElement.prototype, 'scrollIntoView', {
      configurable: true,
      value(this: HTMLElement) {
        scrolled.push(this.id);
      },
    });
    try {
      serve(() => json(Hits));
      mount();
      const { user, input } = await openPalette();
      await user.type(input, 'Pe');
      await screen.findByRole('listbox');

      await user.keyboard('{ArrowUp}');
      const last = screen.getByRole('option', { name: /Fuel types/ });
      await waitFor(() => expect(scrolled.at(-1)).toBe(last.id));
    } finally {
      Reflect.deleteProperty(HTMLElement.prototype, 'scrollIntoView');
    }
  });

  it('клік по довіднику веде в його конструктор', async () => {
    serve(() => json(Hits));
    mount();
    const { user, input } = await openPalette();

    await user.type(input, 'Fu');
    await user.click(await screen.findByRole('option', { name: /Fuel types/ }));

    await waitFor(() =>
      expect(screen.getByTestId('location').textContent).toBe('/admin/registries/FUEL/definition'),
    );
  });

  it('Escape закриває палітру й повертає фокус на кнопку пошуку', async () => {
    serve(() => json(Hits));
    mount();
    const { user } = await openPalette();
    const button = screen.getByRole('button', { name: t('search.open'), hidden: true });

    await user.keyboard('{Escape}');

    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    await waitFor(() => expect(document.activeElement).toBe(button));
  });
});

describe('палітра: область результатів досяжна з клавіатури (batch-2-a, дефект 6)', () => {
  it('Tab із поля пошуку веде в область прокрутки — axe scrollable-region-focusable', async () => {
    /*
     * ⛔ Mutation proof: remove `tabIndex={0}` from `.ecr-palette-body` — the options have
     * `tabIndex={-1}`, so Tab skips the area, and both assertions fail.
     */
    serve(() => json(Hits));
    mount();
    const { user, input } = await openPalette();

    await user.type(input, 'Pe');
    await screen.findByRole('listbox');

    const body = document.querySelector<HTMLElement>('.ecr-palette-body');
    expect(body?.tabIndex).toBe(0);

    input.focus();
    await user.tab();
    expect(document.activeElement).toBe(body);
  });
});
