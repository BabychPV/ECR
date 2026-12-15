import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SheetFillSummary } from '@/features/documents/SheetFillSummary';
import { summarize, type TableStatus } from '@/features/documents/api';
import { testTheme } from '@/test/render';
import { issueErrorsKey } from '@/features/documents/issues/issueErrorsKey';

/**
 * Споживач `GET /api/v1/documents/{id}/tables/status` (`BE-10`).
 *
 * ⛔ Перевіряється рівно те, чим на клієнті найлегше збрехати: «перевірку не
 * запускали» не має виглядати як «порушень немає». На сервері цей поділ несе
 * `null` у `errorCount`; тут доводиться, що клієнт його НЕ втрачає —
 * `errorCount: null` дає ВІДСУТНІСТЬ крапки, а не зелений стан, тоді як
 * `errorCount: 0` (перевірили, чисто) — теж відсутність, але вже інша за
 * змістом, і `errorCount: 1` — крапку.
 */
function respond(tables: TableStatus[]): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input.toString();

      if (!url.includes('/api/v1/documents/7/tables/status')) {
        throw new Error(`Немає мока для ${url}`);
      }

      return new Response(JSON.stringify(tables), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
}

function show(modelErrors?: number | null): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  // ✎ fx-issues-counters-1215: модель кладе підсумок з областями (`IssueSummary`), а не голе число.
  if (modelErrors !== undefined) {
    client.setQueryData(
      issueErrorsKey(7, 202601),
      modelErrors === null ? null : { document: { errors: modelErrors, warnings: 0 }, sheet: { errors: 0, warnings: 0 } },
    );
  }

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <SheetFillSummary documentId={7} periodKey={202601} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

function table(patch: Partial<TableStatus>): TableStatus {
  return {
    tableDefId: 1,
    sheetCode: 'S1',
    filledCells: 0,
    inputCells: 4,
    isClosed: false,
    rowCount: 4,
    errorCount: null,
    warningCount: null,
    ...patch,
  };
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('SheetFillSummary', () => {
  /**
   * `U-06`: дріб не лишається голим.
   *
   * ⛔ Що саме доводиться. Тут стояв `toBe('2 / 3')` — і він лишався б
   * ЗЕЛЕНИМ при рівно тій ваді, про яку звіт: число правильне, а що воно
   * рахує, не сказано ніде. Тому перевіряється не саме число, а те, що
   * підпис береться з каталогу за ключем `document.tablesFilledInDocument` і несе
   * ОБИДВА числа. Каталог у компонентних тестах порожній, тож `t()`
   * навмисно повертає `⟦ключ (параметри)⟧` — саме в цьому вигляді ключ і
   * параметри видно в DOM.
   *
   * ⚠ Що текст за цим ключем справді СЛОВА, а не знову дріб, доводить
   * сусідній `sheet-fill-summary.label.test.ts` — по самому `09-seed.sql`.
   */
  it('показує підпис із каталогу (ключ + обидва числа), а не голий дріб', async () => {
    respond([
      table({ tableDefId: 1, filledCells: 4, inputCells: 4 }),
      table({ tableDefId: 2, filledCells: 3, inputCells: 4 }),
      table({ tableDefId: 3, filledCells: 0, inputCells: 0 }),
    ]);

    show();

    await waitFor(() => {
      const text = screen.getByTestId('sheet-fill-count').textContent ?? '';

      expect(text).toContain('document.tablesFilledInDocument (');
      expect(text).toContain('filled=1');
      expect(text).toContain('total=2');
    });

    // ⛔ І прямо: голого дробу «2 / 3» на екрані більше немає. Без цього
    // рядка тест лишився б зеленим, якби підпис приписали ПОРУЧ із дробом,
    // а сам дріб залишили — тобто вада «два показники, один без пояснення»
    // проїхала б.
    expect(screen.getByTestId('sheet-fill-count').textContent?.trim()).not.toBe('1 / 2');
  });

  /**
   * ✎ 12.11 (U3, живий прохід W15r): «Tables filled completely in the whole document: 0 of 49» на документі з даними в
   * багатьох таблицях. Число правильне (повністю = КОЖНА вхідна комірка, необовʼязкові теж), але без числа таблиць із
   * даними читалося як «нічого не введено». ⛔ Червоне без фіксу: немає `withData` і параметра підпису.
   */
  it('U3: поруч із «повністю» — скільки таблиць мають дані; підказка пояснює «повністю»', async () => {
    respond([
      table({ tableDefId: 1, filledCells: 3, inputCells: 4 }),
      table({ tableDefId: 2, filledCells: 1, inputCells: 40 }),
      table({ tableDefId: 3, filledCells: 0, inputCells: 4 }),
    ]);

    show();

    await waitFor(() => {
      const text = screen.getByTestId('sheet-fill-count').textContent ?? '';

      expect(text).toContain('withData=2');
      expect(text).toContain('filled=0');
      expect(text).toContain('total=3');
    });
    expect(screen.getAllByText('⟦document.tablesFilledHint⟧', { selector: '[data-hint-text]' })).toHaveLength(1);
    expect(summarize([table({ filledCells: 2, inputCells: 4 }), table({ tableDefId: 2, filledCells: 0, inputCells: 0 })]).withData).toBe(1);
  });

  it('рахує заповненими лише таблиці, у яких закриті всі вхідні комірки', async () => {
    respond([
      table({ tableDefId: 1, filledCells: 4, inputCells: 4 }),
      table({ tableDefId: 2, filledCells: 3, inputCells: 4 }),
    ]);

    show();

    await waitFor(() => {
      // ⚠ Числа читаються з параметрів підпису (`U-06`): каталог у тестах
      // порожній, тож `t()` віддає `⟦ключ (filled=1, total=2)⟧`.
      const text = screen.getByTestId('sheet-fill-count').textContent ?? '';

      expect(text).toContain('filled=1');
      expect(text).toContain('total=2');
    });
  });

  /**
   * ⛔ `R-13`. Тут стояло протилежне твердження — «таблиця без жодної вхідної
   * комірки заповнена, інакше документ ніколи не дійде до 100 %» — і саме воно
   * давало «92 of 92» на ПОРОЖНЬОМУ документі живого стенда: кожна таблиця,
   * у якої сервер не нарахував вхідних комірок, ішла в чисельник. Тепер вона
   * не йде ні в чисельник, ні в знаменник; 100 % досяжні так само — коли
   * заповнено все, що є заповнювати.
   */
  it('таблиця без вхідних комірок не рахується НІ заповненою, НІ взагалі', () => {
    const summary = summarize([
      table({ tableDefId: 1, filledCells: 4, inputCells: 4 }),
      table({ tableDefId: 2, filledCells: 0, inputCells: 0 }),
      table({ tableDefId: 3, filledCells: 0, inputCells: 0 }),
    ]);

    expect(summary.filled).toBe(1);
    expect(summary.total).toBe(1);
  });

  it('документ, де нічого заповнювати, не показує «0 of 0»', async () => {
    respond([table({ tableDefId: 1, filledCells: 0, inputCells: 0 })]);

    show();

    await waitFor(() => {
      expect(fetch).toHaveBeenCalled();
    });

    expect(screen.queryByTestId('sheet-fill-count')).toBeNull();
  });

  it('не показує крапку помилки, доки документ не перевіряли', async () => {
    respond([table({ errorCount: null, warningCount: null })]);

    show();

    await waitFor(() => {
      expect(screen.getByTestId('sheet-fill-summary')).toBeTruthy();
    });

    expect(screen.queryByTestId('sheet-fill-error-dot')).toBeNull();
  });

  it('показує крапку помилки, коли перевірка знайшла порушення', async () => {
    respond([table({ errorCount: 1, warningCount: 0 })]);

    show();

    await waitFor(() => {
      expect(screen.getByTestId('sheet-fill-error-dot')).toBeTruthy();
    });
  });

  it('відрізняє «перевірили, чисто» від «не перевіряли»', () => {
    // ⛔ Саме тут і ховається неправда, якщо `null` звести до нуля: обидва
    // випадки дали б `hasErrors === false`, і клієнт більше не мав би чим
    // відрізнити сірий стан від зеленого.
    expect(summarize([table({ errorCount: 0, warningCount: 0 })]).hasErrors).toBe(false);
    expect(summarize([table({ errorCount: null, warningCount: null })]).hasErrors).toBeNull();
  });

  /*
   * ⛔ integ-fx-grid-freshness AC-2 (тестер A-02, знімок 212): після вставки 3×3 сервер рахував таблиці «1 помилку» (ворота «ще
   * перераховується» / «результати застаріли»), а Issues — «No issues»: шапка й інспектор розходились. Крапка — з моделі Issues.
   */
  it.each([
    ['модель Issues: 0 помилок — крапки немає, хоч сервер рахує 1', 0, false],
    ['модель Issues: 2 помилки — крапка є', 2, true],
    ['моделі ще немає (перевірка не прочитана) — сире число сервера', null, true],
  ])('%s', async (_name, modelErrors, dot) => {
    respond([table({ errorCount: 1, warningCount: 0 })]);

    show(modelErrors);

    await waitFor(() => {
      expect(screen.getByTestId('sheet-fill-summary')).toBeTruthy();
    });
    expect(screen.queryByTestId('sheet-fill-error-dot') !== null).toBe(dot);
  });

  it('модель є, а документ не перевіряли — крапки немає («не знаємо» не стає «є помилки»)', async () => {
    respond([table({ errorCount: null, warningCount: null })]);

    show(3);

    await waitFor(() => {
      expect(screen.getByTestId('sheet-fill-summary')).toBeTruthy();
    });
    expect(screen.queryByTestId('sheet-fill-error-dot')).toBeNull();
  });
});