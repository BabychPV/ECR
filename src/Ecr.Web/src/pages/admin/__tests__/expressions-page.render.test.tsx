import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { ExpressionsPage } from '@/pages/admin/ExpressionsPage';
import { testTheme } from '@/test/render';

/**
 * Q-275 (побічна знахідка Q-274): `GET /api/v1/templates/{id}/versions` —
 * курсорний ендпоінт (Q-225), відповідь `{items, nextCursor, totalCount}`, а
 * НЕ голий масив.
 *
 * ⛔ Сторінка типізувала цю відповідь як `TemplateVersionSummary[]` і читала
 * `versions.data ?? []` — `.data` при пагінованій відповіді НЕ `undefined`,
 * а об'єкт-обгортка, тож `?? []` не рятував, і `.map` нижче падав
 * `TypeError` на кожному відкритті вкладки «Вираз шаблону» (діалект
 * `Template` — початковий за замовчуванням) — той самий дефект, що Q-274 в
 * `CreateProjectModal.tsx`, знайдений тим самим агентом як побічна знахідка.
 *
 * ⚠ Мокається САМЕ РЕАЛІСТИЧНА пагінована форма відповіді (об'єкт-обгортка з
 * `items`), а не голий масив — тест, який мокає голий масив, лишився б
 * зеленим і до, і після фіксу і не довів би нічого.
 */
/**
 * ✎ B114: Monaco — заглушка, як у тестах самого редактора (`ExpressionEditor.*.test.tsx`).
 * ⛔ Без неї `ExpressionEditor` вантажив СПРАВЖНІЙ чанк `./monaco` (~818 КБ gzip) через `await import()`; у повному
 * прогоні під навантаженням його обчислення в jsdom не встигало за 10 с, і `afterAll` з `settleDynamicImports`
 * (`vi.dynamicImportSettled`) падав таймаутом — 3 з 3 повних прогонів на Windows 18.11, окремо зелений.
 * Предмет тесту (Q-275: пагінована відповідь версій) від Monaco не залежить; редактор лишається справжнім.
 */
vi.mock('@/features/expressions/monaco', () => {
  const model = { getValue: () => '', dispose: () => {} };

  return {
    LightTheme: 'ecr-light',
    DarkTheme: 'ecr-dark',
    prepare: () => 'ecr-methodology',
    applyGrammar: () => {},
    switchLanguage: () => {},
    setTheme: () => {},
    showDiagnostics: () => {},
    create: () => ({
      getValue: () => '',
      setValue: () => {},
      getModel: () => model,
      onDidChangeModelContent: () => {},
      dispose: () => {},
    }),
  };
});

function respond(routes: Record<string, unknown>): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();
      const path = url.split('?')[0] ?? url;

      const body = routes[path];
      if (body === undefined) {
        throw new Error(`Немає мока для ${url}`);
      }

      return new Response(JSON.stringify(body), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <ExpressionsPage />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

// ⛔ Один тест, не декілька — той самий клас вартості, що
// `create-project-modal.render.test.tsx` (Q-274): повний рендер цієї
// сторінки в jsdom (Mantine `Select`, редактор виразів) сам по собі йде
// довго незалежно від коректності коду.
describe('ExpressionsPage і пагінована відповідь версій шаблону (Q-275)', () => {
  it(
    'не падає й показує версію шаблону з РЕАЛІСТИЧНОЇ пагінованої відповіді',
    async () => {
      respond({
        '/api/v1/templates': {
          items: [{ id: 1, code: 'GEN72571044', versionCount: 1 }],
          nextCursor: null,
          totalCount: 1,
        },
        '/api/v1/templates/1/versions': {
          items: [
            {
              id: 10,
              version: '1.0.0.0',
              status: 'Published',
              presentationRevision: 0,
              clonedFromVersionId: null,
              publishedAt: '2026-09-12T00:00:00Z',
            },
          ],
          nextCursor: null,
          totalCount: 1,
        },
      });

      // ⛔ Головне твердження: до фіксу дані версій приходили як
      // `{items: [...]}`, а сторінка читала `.data` напряму — щойно запит
      // `template-versions` вирішувався, `.map` на об'єкті падав
      // `TypeError`, і саме це мало зʼявитися тут.
      show();

      // ⛔ Список треба ВІДКРИТИ. Раніше цього рядка не було, і тест
      // знаходив опцію лише тому, що Mantine `Combobox` за замовчуванням
      // тримає випадний блок змонтованим (`keepMounted: true`) навіть
      // закритим. Тобто тест стверджував про текст, якого користувач НЕ
      // бачить, — і тримався на побічному ефекті бібліотеки.
      //
      // ⚠ Тема тестів (`@/test/render`) цей дефолт знімає: змонтований
      // floating-елемент коштує в jsdom ~40с на компонент, і саме він
      // робив гейт `client` нестабільним. Клік повертає перевірці той
      // самий сенс, але через дію, яку справді виконує людина.
      const user = userEvent.setup();
      // ⛔ Причина флейка (13/20 → зависання до таймауту): поле версії рендериться ОДРАЗУ, але
      // disabled={versionsPending}, доки йдуть запити шаблонів і версій. indByRole знаходить
      // його вимкненим, user.click по вимкненому полі нічого не відкриває, і опція, що з'явиться
      // пізніше, ніколи не буде видима. Клікати можна лише по доступному полю.
      const versionField = await screen.findByRole(
        'textbox',
        { name: /expressions\.templateVersion/ },
        { timeout: 60_000 },
      );
      await waitFor(() => expect((versionField as HTMLInputElement).disabled).toBe(false), {
        timeout: 60_000,
      });
      await user.click(versionField);

      /*
       * ✎ ЗМІНА ПОВЕДІНКИ, а не підгін локатора. Тут стояло
       * `'1.0.0.0 · Published'` — тобто перевірялося, що в підпис варіанта
       * доходить КОД СЕРВЕРА. Відтепер статус версії всюди береться з
       * каталогу (`statusKey('version', …)`), як і в `StatusBadge`: та сама
       * версія не може називатися в таблиці однією мовою, а у випадному
       * списку — англійським `Published`.
       *
       * ⚠ Предмет тесту не змінився й не ослаб: він про те, що сторінка НЕ
       * падає на пагінованій відповіді (`Q-275`) і показує версію. Підпис
       * лишається в тому ж вузлі, лише його друга половина тепер із
       * каталогу — без завантаженого каталогу `t()` чесно повертає
       * позначений ключ, і саме з ним тут і звіряємося.
       */
      expect(
        await screen.findByText('1.0.0.0 · ⟦status.version.Published⟧', {}, { timeout: 400_000 }),
      ).toBeDefined();
    },
    400_000,
  );
});
