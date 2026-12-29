import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { act, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider, useQuery } from '@tanstack/react-query';
import { createMemoryRouter, RouterProvider } from 'react-router-dom';
import { theme } from '@/shared/theme/theme';
import { AppLayout } from '@/app/AppLayout';
import { apiFetch, resetSignOutForTests } from '@/api/client';
import { isCatalogResolved, language, loadCatalog, setLanguage } from '@/shared/i18n';

/**
 * fx-first-request-language: a page asks the server only when the language of the person is known. The profile of a person who reads
 * Russian says «en» until the saved settings arrive; whatever was asked in between came in English and stayed on the screen.
 */
interface Sent {
  readonly url: string;
  readonly language: string | null;
}

/** What needs no language: who the person is, and the settings the language comes from. */
const Before = /\/api\/v1\/(me(\/preferences)?|ui-strings\/.*|languages)(\?|$)/;

/** Any page: a request of its own, about nothing the shell knows. */
function Page(): JSX.Element {
  const text = useQuery({ queryKey: ['any-page'], queryFn: () => apiFetch<{ text: string }>('/api/v1/any-page') });

  return <div>{text.data?.text ?? 'page'}</div>;
}

function open(preferences: Promise<Response>, options: { profile?: string; texts?: (url: string) => Promise<void> | undefined } = {}): Sent[] {
  const sent: Sent[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      sent.push({ url, language: new Headers(init?.headers).get('Accept-Language') });
      if (url.includes('/api/v1/me/preferences')) return (await preferences).clone();
      const lang = /\/ui-strings\/([a-z]+)/.exec(url)?.[1];
      if (lang !== undefined) await options.texts?.(url);
      const body = /\/api\/v1\/me(\?|$)/.test(url)
        ? { userId: 1, userName: 'tester', language: options.profile ?? 'en', permissions: [], isSimulation: false, mustChangePassword: false }
        : lang !== undefined
          ? { languageCode: lang, revision: 1, strings: {} }
          : url.includes('/languages') || url.includes('/api/v1/jobs')
            ? []
            : url.includes('/any-page')
              ? { text: 'the page answered' }
              : { items: [], nextCursor: null };

      return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
    }),
  );
  const router = createMemoryRouter([
    { path: '/', element: <AppLayout />, children: [{ index: true, element: <Page />, handle: { labelKey: 'home.label' } }] },
  ]);
  render(
    <MantineProvider theme={theme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <RouterProvider router={router} />
      </QueryClientProvider>
    </MantineProvider>,
  );

  return sent;
}

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
const dependent = (sent: Sent[]): Sent[] => sent.filter((request) => !Before.test(request.url));

afterEach(() => {
  resetSignOutForTests();
  vi.unstubAllGlobals();
  setLanguage('en');
  globalThis.localStorage.clear();
});

describe('AppLayout: no request in a language that is not the one of the person', () => {
  it('a page waits for the saved language, and everything is asked in it, once', async () => {
    let arrive: (response: Response) => void = () => undefined;
    const sent = open(new Promise((resolve) => (arrive = resolve)));
    await waitFor(() => expect(sent.some((request) => request.url.includes('/ui-strings/en'))).toBe(true));
    await act(() => new Promise((resolve) => setTimeout(resolve, 60)));
    expect(dependent(sent)).toEqual([]);

    await act(async () => arrive(json([{ key: 'language', value: 'ru' }])));
    await screen.findByText('the page answered');

    expect(language()).toBe('ru');
    expect(new Set(dependent(sent).map((request) => request.language))).toEqual(new Set(['ru']));
    expect(sent.filter((request) => request.url.includes('/any-page'))).toHaveLength(1);
  });

  it.each([
    ['there is no saved language', () => json([])],
    ['the settings cannot be read', () => json({}, 503)],
    ['the settings are the language of the profile', () => json([{ key: 'language', value: 'en' }])],
  ])('opens in the language of the profile when %s, and loads its texts once', async (_, answer) => {
    const sent = open(Promise.resolve(answer()));
    await screen.findByText('the page answered');

    expect(new Set(dependent(sent).map((request) => request.language))).toEqual(new Set(['en']));
    expect(sent.filter((request) => request.url.includes('/ui-strings/'))).toHaveLength(1);
  });

  // Which of the two comes first is chance: the count of requests of an opening differed by one from time to time.
  it('settings that come after the texts of the same language do not ask for them again', async () => {
    let arrive: (response: Response) => void = () => undefined;
    // A language of its own: the texts once loaded stay in the memory of the module.
    const sent = open(new Promise((resolve) => (arrive = resolve)), { profile: 'it' });
    await waitFor(() => expect(isCatalogResolved('it', 'private')).toBe(true));
    await act(async () => arrive(json([{ key: 'language', value: 'it' }])));
    await screen.findByText('the page answered');

    expect(language()).toBe('it');
    expect(sent.filter((request) => request.url.includes('/ui-strings/'))).toHaveLength(1);
  });

  it('a language chosen later does not take the open page away', async () => {
    open(Promise.resolve(json([])));
    await screen.findByText('the page answered');

    act(() => setLanguage('ru'));

    expect(screen.getByText('the page answered')).toBeTruthy();
  });

  it('texts of the saved language that do not come do not keep the person out either', async () => {
    // Another language than in the other cases: the texts once loaded stay in the memory of the module.
    open(Promise.resolve(json([{ key: 'language', value: 'kz' }])), {
      texts: (url) => (url.includes('/ui-strings/kz') ? new Promise(() => undefined) : undefined),
    });

    expect(await screen.findByText('the page answered', {}, { timeout: 6_000 })).toBeTruthy();
  }, 10_000);

  // The texts of the sign-in page make their language the active one when they arrive: nobody has asked for the person's own texts in it.
  it('sign-in texts that arrive after the texts of the person do not leave an endless spinner', async () => {
    let signInTexts: () => void = () => undefined;
    let settings: (response: Response) => void = () => undefined;
    const late = new Promise<void>((resolve) => (signInTexts = resolve));
    const sent = open(new Promise((resolve) => (settings = resolve)), {
      profile: 'de',
      texts: (url) => (url.includes('scope=public') ? late : undefined),
    });
    const signIn = loadCatalog('fr', 'public');
    await waitFor(() => expect(sent.some((request) => request.url.includes('/ui-strings/de'))).toBe(true));
    await waitFor(() => expect(isCatalogResolved('de', 'private')).toBe(true));
    await act(async () => {
      signInTexts();
      await signIn;
      settings(json([]));
    });

    expect(await screen.findByText('the page answered', {}, { timeout: 6_000 })).toBeTruthy();
  }, 10_000);

  it('settings that never answer do not keep the person out', async () => {
    open(new Promise(() => undefined));

    expect(await screen.findByText('the page answered', {}, { timeout: 6_000 })).toBeTruthy();
  }, 10_000);
});
