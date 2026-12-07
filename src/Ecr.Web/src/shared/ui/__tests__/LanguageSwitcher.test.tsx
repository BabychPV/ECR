import { describe, it, expect, vi, afterEach } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { useEffect, type JSX } from 'react';
import { LanguageSwitcher, resetLanguageCoverage } from '@/shared/ui/LanguageSwitcher';
import { useCatalog } from '@/shared/i18n/useCatalog';
import { loadCatalog, setLanguage, t } from '@/shared/i18n';

/**
 * Перемикач мови (T9 директиви №11, `ФВ-14.9`).
 *
 * ⛔ Мов у розкривному списку РІВНО ТРИ — `en`/`ru`/`kz`. Реєстр
 * (`sys_ecr.Language`) уже давно має саме ці три (`09-seed.sql`), і `uk` тут
 * НЕ додається: це попереднє, вже узгоджене рішення проєкту, а не пропуск.
 *
 * ⚠ Переклади `ru`/`kz` для ~450 рядків — робота термінолога (`C-7`), не
 * цього перемикача. Фікстури нижче симулюють гіпотетичний перекладений
 * рядок, щоб довести, що перемикання ФАКТИЧНО тягне і показує чужий каталог,
 * а не лише запам'ятовує код мови, — це фікстура відповіді сервера для
 * тесту, не вигадана клієнтом локалізація продукту.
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

/** Сторінка, що підписана на каталог так само, як `AppLayout`/`LoginPage`. */
function Page(): JSX.Element {
  useCatalog();

  useEffect(() => {
    // Так само, як `AppLayout` тягне приватний каталог одразу після входу.
    void loadCatalog('en', 'private');
  }, []);

  return (
    <>
      <LanguageSwitcher />
      <p>{t('nav.documents')}</p>
      {/* Маркер, а не сам напис: дає тесту дочекатися завершення
          мережевого `loadCatalog`, навіть коли видимий напис не міняється
          (наприклад, тому що переклад підмінено англійським). */}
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


/** ✎ C-13: мова в меню — `SegmentedControl`, як тема й щільність поруч, а не рідний `<select>`; мови — підписи радіокнопок. */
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
  // ⚠ Каталог живе в модулі й переживає тест (як у `catalog.test.tsx`):
  // повертаємо мову за замовчуванням, щоб один тест не впливав на інший.
  setLanguage('en');
});

describe('Перемикач мови інтерфейсу', () => {
  // AN-40 / L9-13: ознака перекладу — з реєстру мов; повні каталоги інших мов не тягнуться.
  // Мутація (лише локально): `flagged` завжди `false` — `routes` кидає на неочікуваний `/ui-strings/ru`, червоніє.
  it('L9-13: hasTranslations із реєстру — меню не тягне каталоги мов, неперекладена мова схована', async () => {
    routes({
      '/api/v1/languages': [
        { code: 'en', nameNative: 'English', isDefault: true, hasTranslations: true },
        { code: 'ru', nameNative: 'Русский', isDefault: false, hasTranslations: true },
        { code: 'kz', nameNative: 'Қазақша', isDefault: false, hasTranslations: false },
      ],
      // Лише каталог поточної мови, який тягне сама сторінка (`loadCatalog`).
      '/api/v1/ui-strings/en': { languageCode: 'en', revision: 1, strings: {} },
    });

    show();

    expect(await offeredLanguages()).toEqual(['English', 'Русский']);

    const fetched = vi.mocked(fetch).mock.calls.map(([input]) => String(input));
    expect(fetched.filter((url) => url.includes('/api/v1/ui-strings/') && !url.includes('/ui-strings/en'))).toEqual([]);
  });

  // ✎ C-13: мова — перемикач, як тема й щільність поруч, і для п'яти мов теж; рідного `<select>` у меню немає.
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
      // ⚠ `ru` — рівно те, що віддає сервер без перекладів: англійський текст
      // під чужою мовою (`UiStringResolver.Compose`).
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

    // ⛔ Мутація «повернути `languages.data` без фільтра» лишає «Русский» — і
    // перелік тут червоніє.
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
    // Дати зрізам мов доїхати, перш ніж стверджувати відсутність.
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

        // ⚠ Фікстура тесту, не переклад продукту (`C-7`): доводить лише, що
        // перемикач ФАКТИЧНО тягне чужий каталог, а не просто запам'ятовує
        // код мови.
        strings: { 'nav.documents': 'Документы (тест)', 'test.marker': 'ru-loaded' },
      },
    });

    show();

    expect(await screen.findByText('en-loaded')).toBeDefined();
    expect(screen.getByText('Documents')).toBeDefined();

    await chooseLanguage('Русский');

    // Маркер підтверджує, що `ru`-каталог доїхав, перш ніж перевіряти напис.
    expect(await screen.findByText('ru-loaded')).toBeDefined();

    // ⛔ D-134: якби перемикач лише кликав `setLanguage` і НЕ тягнув каталог
    // обраної мови (`loadCatalog`), `t()` і далі читав би єдиний завантажений
    // каталог (`en`) — напис лишався б «Documents» назавжди, хоч би скільки
    // мов з'явилося в реєстрі з реальними перекладами.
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

    // Дає мережевому `loadCatalog` усередині обробника завершитися.
    expect(await screen.findByText('kz-loaded')).toBeDefined();

    // ⛔ D-134: якби перемикач НЕ кликав `setLanguage` (лише `loadCatalog`),
    // вибір ніколи не потрапляв би в `localStorage`, і `preferredLanguage()`
    // на сторінці входу після виходу знову показував би англійську, скільки
    // разів людина не перемикала б мову в застосунку.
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

      // ⚠ Композиція «оригінал + переклад» — на СЕРВЕРІ
      // (`UiStringResolver.Compose`): відповідь на запит `ru`-каталогу вже
      // містить англійське значення там, де перекладу немає. Це і є та
      // поведінка, яку мав перевірити T9, а не вигадати.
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

    // Той самий напис — англійською, під мовою `ru` — а не `⟦nav.documents⟧`.
    expect(screen.getByText('Documents')).toBeDefined();
    expect(screen.queryByText('⟦nav.documents⟧')).toBeNull();
  });
});
