import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider, useQuery } from '@tanstack/react-query';
import { useEffect, type JSX } from 'react';
import { LanguageSwitcher, resetLanguageCoverage } from '@/shared/ui/LanguageSwitcher';
import { useCatalog } from '@/shared/i18n/useCatalog';
import { language, loadCatalog, setLanguage } from '@/shared/i18n';

/**
 * CL-29: React Query keys of server responses with localized text do not contain the language, so after
 * switching, responses stayed in the old language (staleTime 30 s). The switcher must refetch
 * the active `health`/`jobs`/`jobs-summary`/`job` queries and template structures - now in the new language - and not touch the rest.
 */
const LOCALIZED: readonly (readonly unknown[])[] = [
  ['health', 'db'],
  ['health', 'ready'],
  ['jobs', false],
  ['jobs-summary', false],
  ['job', 'j#1'],
  ['templates', 'version', 7],
];

const OTHER_KEY = ['periods', 'list'] as const;

const seen = new Map<string, string[]>();

function record(key: readonly unknown[]): string {
  const id = JSON.stringify(key);
  seen.set(id, [...(seen.get(id) ?? []), language()]);
  return id;
}

function routes(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();
      const body = url.includes('/api/v1/languages')
        ? [
            { code: 'en', nameNative: 'English', isDefault: true },
            { code: 'kz', nameNative: 'Қазақша', isDefault: false },
          ]
        : url.includes('/ui-strings/kz')
          ? { languageCode: 'kz', revision: 1, strings: { 'test.marker': 'kz-loaded' } }
          : { languageCode: 'en', revision: 1, strings: { 'test.marker': 'en-loaded' } };

      return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
    }),
  );
}

function Probe({ queryKey }: { queryKey: readonly unknown[] }): null {
  // staleTime is infinite: queries do not refetch on their own - only on invalidation.
  useQuery({ queryKey, queryFn: async () => record(queryKey), staleTime: Infinity });
  return null;
}

function Page(): JSX.Element {
  useCatalog();

  useEffect(() => {
    void loadCatalog('en', 'private');
  }, []);

  return (
    <>
      <LanguageSwitcher />
      {[...LOCALIZED, OTHER_KEY].map((key) => (
        <Probe key={JSON.stringify(key)} queryKey={key} />
      ))}
    </>
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
  resetLanguageCoverage();
  localStorage.clear();
  setLanguage('en');
  seen.clear();
});

describe('Перемикач мови інвалідує локалізовані серверні запити (CL-29)', () => {
  it('після зміни мови health/jobs перезапитуються з новою мовою, решта кешу не чіпається', async () => {
    routes();
    render(
      <MantineProvider>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <Page />
        </QueryClientProvider>
      </MantineProvider>,
    );

    // Initial load - in English, once each.
    await waitFor(() => expect(seen.size).toBe(LOCALIZED.length + 1));
    for (const [id, langs] of seen) expect({ id, langs }).toEqual({ id, langs: ['en'] });

    // ✎ C-13: the language in the menu is a SegmentedControl (radio buttons), not a native <select>.
    fireEvent.click(within(await screen.findByLabelText('⟦profile.language⟧')).getByRole('radio', { name: 'Қазақша' }));
    expect(language()).toBe('kz');

    // ⛔ Mutation "remove the invalidateQueries loop in applyLanguage" - no refetches: the test is red.
    for (const key of LOCALIZED) {
      const id = JSON.stringify(key);
      await waitFor(() => expect({ id, langs: seen.get(id) }).toEqual({ id, langs: ['en', 'kz'] }));
    }

    // The foreign key was not refetched.
    expect(seen.get(JSON.stringify(OTHER_KEY))).toEqual(['en']);
  });
});
