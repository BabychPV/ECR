import { describe, it, expect, vi, afterEach } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { useEffect, type JSX } from 'react';
import { LanguageSwitcher, resetLanguageCoverage } from '@/shared/ui/LanguageSwitcher';
import { useCatalog } from '@/shared/i18n/useCatalog';
import { loadCatalog, setLanguage, t } from '@/shared/i18n';

/**
 * Language switcher (T9 of directive №11, `FV-14.9`).
 *
 * ⛔ The dropdown has EXACTLY THREE languages - `en`/`ru`/`kz`. The registry
 * (`sys_ecr.Language`) has long had exactly these three (`09-seed.sql`), and `uk` is
 * NOT added here: this is a prior, already agreed project decision, not an omission.
 *
 * ⚠ The `ru`/`kz` translations for ~450 strings are the terminologist's job (`C-7`), not
 * this switcher's. The fixtures below simulate a hypothetical translated
 * string, to prove that switching ACTUALLY fetches and shows the other catalog,
 * and does not merely remember the language code - this is a server response fixture for the
 * test, not a product localization invented by the client.
 */
function routes(map: Record<string, unknown>): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();

      for (const [needle, body] of Object.entries(map)) {
        if (url.includes(needle)) {
          return new Response(JSON.stringify(body), {
            status: 200,
            headers: { 'Content-Type': 'application/json' },
          });
        }
      }

      throw new Error(`Тест не очікував запиту: ${url}`);
    }),
  );
}

const Languages = [
  { code: 'en', nameNative: 'English', isDefault: true },
  { code: 'ru', nameNative: 'Русский', isDefault: false },
  { code: 'kz', nameNative: 'Қазақша', isDefault: false },
];

/** A page subscribed to the catalog the same way as `AppLayout`/`LoginPage`. */
function Page(): JSX.Element {
  useCatalog();

  useEffect(() => {
    // The same way `AppLayout` pulls the private catalog right after login.
    void loadCatalog('en', 'private');
  }, []);

  return (
    <>
      <LanguageSwitcher />
      <p>{t('nav.documents')}</p>
      {/* A marker, not the label itself: lets the test wait for the network
          `loadCatalog` to finish, even when the visible label does not change
          (for example because the translation is replaced with English). */}
      <p>{t('test.marker')}</p>
    </>
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <Page />
      </QueryClientProvider>
    </MantineProvider>,
  );
}


/** ✎ C-13: the language in the menu is a `SegmentedControl`, like the theme and density next to it, not a native `<select>`; languages are the radio button labels. */
async function offeredLanguages(): Promise<string[]> {
  const group = await screen.findByLabelText('⟦profile.language⟧');
  return within(group)
    .getAllByRole('radio')
    .map((radio) => (radio as HTMLInputElement).labels?.[0]?.textContent ?? '');
}

async function chooseLanguage(name: string): Promise<void> {
  const group = await screen.findByLabelText('⟦profile.language⟧');
  fireEvent.click(within(group).getByRole('radio', { name }));
}
afterEach(() => {
  vi.unstubAllGlobals();
  resetLanguageCoverage();
  localStorage.clear();
  // ⚠ The catalog lives in the module and outlives the test (as in `catalog.test.tsx`):
  // we restore the default language so one test does not affect another.
  setLanguage('en');
});

describe('Перемикач мови інтерфейсу', () => {
  // AN-40 / L9-13: the translation flag comes from the language registry; full catalogs of other languages are not fetched.
  // Mutation (local only): `flagged` always `false` - `routes` throws on an unexpected `/ui-strings/ru`, goes red.
  it('L9-13: hasTranslations із реєстру — меню не тягне каталоги мов, неперекладена мова схована', async () => {
    routes({
      '/api/v1/languages': [
        { code: 'en', nameNative: 'English', isDefault: true, hasTranslations: true },
        { code: 'ru', nameNative: 'Русский', isDefault: false, hasTranslations: true },
        { code: 'kz', nameNative: 'Қазақша', isDefault: false, hasTranslations: false },
      ],
      // Only the current language catalog, which the page itself fetches (`loadCatalog`).
      '/api/v1/ui-strings/en': { languageCode: 'en', revision: 1, strings: {} },
    });

    show();

    expect(await offeredLanguages()).toEqual(['English', 'Русский']);

    const fetched = vi.mocked(fetch).mock.calls.map(([input]) => String(input));
    expect(fetched.filter((url) => url.includes('/api/v1/ui-strings/') && !url.includes('/ui-strings/en'))).toEqual([]);
  });

  // ✎ C-13: the language is a switcher, like the theme and density next to it, also for five languages; there is no native `<select>` in the menu.
  it('C-13: п\'ять перекладених мов — перемикач із п\'ятьма сегментами, рідного select немає', async () => {
    routes({
      '/api/v1/languages': ['en', 'ru', 'kz', 'de', 'fr'].map((code, index) => ({
        code,
        nameNative: code.toUpperCase(),
        isDefault: index === 0,
        hasTranslations: true,
      })),
      '/api/v1/ui-strings/en': { languageCode: 'en', revision: 1, strings: {} },
    });

    const { container } = render(
      <MantineProvider>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <LanguageSwitcher />
        </QueryClientProvider>
      </MantineProvider>,
    );

    expect(await offeredLanguages()).toEqual(['EN', 'RU', 'KZ', 'DE', 'FR']);
    expect(container.querySelector('select')).toBeNull();
  });

  it('показує мови з реєстру, а не вшиту в збірку трійку', async () => {
    routes({
      '/api/v1/languages': Languages,
      '/api/v1/ui-strings/en': { languageCode: 'en', revision: 1, strings: {} },
    });

    show();

    const labels = await offeredLanguages();

    expect(labels).toEqual(['English', 'Русский', 'Қазақша']);
    expect(labels).not.toContain('Українська');
  });

  it('R-16: мова без жодного власного перекладу не пропонується', async () => {
    routes({
      '/api/v1/languages': Languages,
      '/api/v1/ui-strings/en': {
        languageCode: 'en',
        revision: 1,
        strings: { 'nav.documents': 'Documents', 'test.marker': 'en-loaded' },
      },
      // ⚠ `ru` is exactly what the server returns without translations: English text
      // under a foreign language (`UiStringResolver.Compose`).
      '/api/v1/ui-strings/ru': {
        languageCode: 'ru',
        revision: 1,
        strings: { 'nav.documents': 'Documents', 'test.marker': 'en-loaded' },
      },
      '/api/v1/ui-strings/kz': {
        languageCode: 'kz',
        revision: 1,
        strings: { 'nav.documents': 'Құжаттар (тест)', 'test.marker': 'en-loaded' },
      },
    });

    show();

    // ⛔ The mutation "return `languages.data` without the filter" leaves "Russian" - and
    // the list here goes red.
    await waitFor(async () => {
      expect(await offeredLanguages()).toEqual(['English', 'Қазақша']);
    });
  });

  it('R-16: лише мова за замовчуванням перекладена — перемикача немає зовсім', async () => {
    routes({
      '/api/v1/languages': Languages,
      '/api/v1/ui-strings/': {
        languageCode: 'en',
        revision: 1,
        strings: { 'nav.documents': 'Documents', 'test.marker': 'en-loaded' },
      },
    });

    show();

    expect(await screen.findByText('en-loaded')).toBeDefined();
    // Let the language slices arrive before asserting absence.
    await new Promise((resolve) => setTimeout(resolve, 50));
    expect(screen.queryByLabelText('⟦profile.language⟧')).toBeNull();
  });

  it('ФВ-14.9/T9: перемикання мови показує каталог іншої мови, не лишається на старому', async () => {
    routes({
      '/api/v1/languages': Languages,
      '/api/v1/ui-strings/en': {
        languageCode: 'en',
        revision: 1,
        strings: { 'nav.documents': 'Documents', 'test.marker': 'en-loaded' },
      },
      '/api/v1/ui-strings/ru': {
        languageCode: 'ru',
        revision: 1,

        // ⚠ A test fixture, not a product translation (`C-7`): it only proves that
        // the switcher ACTUALLY fetches the other catalog, and does not just remember
        // the language code.
        strings: { 'nav.documents': 'Документы (тест)', 'test.marker': 'ru-loaded' },
      },
    });

    show();

    expect(await screen.findByText('en-loaded')).toBeDefined();
    expect(screen.getByText('Documents')).toBeDefined();

    await chooseLanguage('Русский');

    // The marker confirms that the `ru` catalog arrived before the label is checked.
    expect(await screen.findByText('ru-loaded')).toBeDefined();

    // ⛔ D-134: if the switcher only called `setLanguage` and did NOT fetch the catalog
    // of the selected language (`loadCatalog`), `t()` would keep reading the only loaded
    // catalog (`en`) - the label would stay "Documents" forever, no matter how many
    // languages with real translations appeared in the registry.
    expect(screen.getByText('Документы (тест)')).toBeDefined();
    expect(screen.queryByText('Documents')).toBeNull();
  });

  it("запам'ятовує обрану мову для наступного відкриття (сторінка входу читає той самий ключ)", async () => {
    routes({
      '/api/v1/languages': Languages,
      '/api/v1/ui-strings/en': {
        languageCode: 'en',
        revision: 1,
        strings: { 'nav.documents': 'Documents', 'test.marker': 'en-loaded' },
      },
      '/api/v1/ui-strings/kz': {
        languageCode: 'kz',
        revision: 1,
        strings: { 'test.marker': 'kz-loaded' },
      },
    });

    show();

    expect(await screen.findByText('en-loaded')).toBeDefined();

    await chooseLanguage('Қазақша');

    // Lets the network `loadCatalog` inside the handler finish.
    expect(await screen.findByText('kz-loaded')).toBeDefined();

    // ⛔ D-134: if the switcher did NOT call `setLanguage` (only `loadCatalog`),
    // the choice would never reach `localStorage`, and `preferredLanguage()`
    // on the login page after logout would show English again, no matter how many
    // times the person switched the language in the application.
    expect(localStorage.getItem('uiLanguage')).toBe('kz');
  });

  it('відсутність перекладу в обраній мові показує англійський оригінал, не порожнечу й не ключ', async () => {
    routes({
      '/api/v1/languages': Languages,
      '/api/v1/ui-strings/en': {
        languageCode: 'en',
        revision: 1,
        strings: { 'nav.documents': 'Documents', 'test.marker': 'en-loaded' },
      },

      // ⚠ The "original + translation" composition happens on the SERVER
      // (`UiStringResolver.Compose`): the response to a `ru` catalog request already
      // contains the English value where there is no translation. This is the
      // behaviour T9 was supposed to verify, not invent.
      '/api/v1/ui-strings/ru': {
        languageCode: 'ru',
        revision: 1,
        strings: { 'nav.documents': 'Documents', 'test.marker': 'ru-loaded' },
      },
    });

    show();

    expect(await screen.findByText('en-loaded')).toBeDefined();

    await chooseLanguage('Русский');

    expect(await screen.findByText('ru-loaded')).toBeDefined();

    // The same label - in English, under the `ru` language - and not `⟦nav.documents⟧`.
    expect(screen.getByText('Documents')).toBeDefined();
    expect(screen.queryByText('⟦nav.documents⟧')).toBeNull();
  });
});
