import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { issue, table } from '@/features/calculationIssues/__tests__/fixtures';
import type { FormulaErrorIssue } from '@/features/calculationIssues/api';
import { CalculationIssuesPanel } from '@/features/documents/CalculationIssuesPanel';
import type { UnmatchedRows } from '@/features/documents/useUnmatchedRows';
import { testTheme } from '@/test/render';

/**
 * ✎ B78 (людина 13.11: «не юзер френдлі, багато тексту»; погоджений макет `B78-calc-issues-mockup.md`): ОДНА панель
 * замість двох банерів — рядок на ПРИЧИНУ з бейджем і людськими назвами; формули й коди — лише в згорнутих
 * «Технічних деталях»; «Відкрити HSE400» лише для причини HSE400; «Показати клітинки/рядки» відкриває першу.
 *
 * ⚠ Каталог у тестах не завантажено — `t` дає позначений ключ `⟦ключ (параметри)⟧`.
 */

const Formula =
  "REGFIELD(REGFIND('LAND_HSE400_COMPOSITION', [Period].Year, [Period].Sequence, REGFIELD(REGFIND('LAND_HSE400_STREAM', REGFIELD([Land_TypeFuel], 'NAME')), 'PREFIX'), 'Density20'), 'VALUE')";

/** Land doc 96: склад HSE400 відсутній — #N/A; паливо вже назвою (сервер, B78). */
function hse400(row: number, column: string, header: string, fuel: string): FormulaErrorIssue {
  return {
    tableCode: 'T1',
    sheetCopyId: null,
    rowKey: `LTD-A0${String(row)}`,
    rowNumber: row,
    columnCode: column,
    columnHeaderL10n: { values: { en: header } },
    kind: 'Error',
    errorCode: '#N/A',
    formula: Formula,
    inputs: [{ tableCode: 'T1', rowKey: `LTD-A0${String(row)}`, columnCode: 'Land_TypeFuel', periodOffset: 0, value: fuel }],
    source: null,
    since: '2026-11-13T10:00:00Z',
    rowLabelL10n: null,
    dependentCount: 0,
    // ✎ no-hardcode-templates PR9d: «читає документ-джерело» — ознака сервера (ребро DOCVALUE), не текст формули.
    sourceTemplateCode: 'SRC_COMPOSITION',
  };
}

function rowsOf(over: Partial<UnmatchedRows>): UnmatchedRows {
  return { issues: [], hints: [], finishedAt: '2026-11-13T11:41:00Z', formulaErrors: [], ...over };
}

function show(rows: UnmatchedRows, onOpenSourceDocument?: () => Promise<boolean>) {
  const onOpenCell = vi.fn();
  render(
    <MantineProvider theme={testTheme}>
      <CalculationIssuesPanel
        userId={7}
        periodKey={202610}
        rows={rows}
        tables={[table(1, '3.00 Stationary equipment')]}
        onOpenCell={onOpenCell}
        onOpenSourceDocument={onOpenSourceDocument}
      />
    </MantineProvider>,
  );

  return onOpenCell;
}

describe('CalculationIssuesPanel (B78)', () => {
  beforeEach(() => window.localStorage.clear());
  afterEach(() => window.localStorage.clear());

  it('HSE400: усі комірки — ОДИН рядок причини з бейджем, паливом назвою і показниками; формул не видно', () => {
    show(
      rowsOf({
        formulaErrors: [
          hse400(1, 'Density', 'Gas density', 'Diesel'),
          hse400(2, 'Density', 'Gas density', 'Diesel'),
          hse400(3, 'Density', 'Gas density', 'Gasoline'),
          { ...hse400(3, 'Heat', 'Lower heating value', 'Gasoline'), dependentCount: 2 },
        ],
      }),
      () => Promise.resolve(true),
    );

    const panel = screen.getByTestId('document-calc-issues');
    expect(panel.getAttribute('data-blocking')).toBe('true');
    expect(screen.getByTestId('document-calc-issues-title').textContent).toContain('document.calcIssues.titleBlocked');

    const causes = screen.getAllByTestId('document-calc-issue');
    expect(causes).toHaveLength(1);
    expect(causes[0]!.getAttribute('data-kind')).toBe('sourceDocument');
    // 4 власні помилки + 2 не оновлені залежні.
    expect(screen.getByTestId('document-calc-issue-count').textContent).toContain('count=6');
    expect(screen.getByTestId('document-calc-issue-title').textContent).toContain('document.calcIssues.hse400.title (count=2)');
    const detail = screen.getByTestId('document-calc-issue-detail').textContent ?? '';
    expect(detail).toContain('Diesel, Gasoline');
    expect(detail).toContain('names=Gas density, Lower heating value');
    expect(detail).toContain('Sheet · 3.00 Stationary equipment');

    // Технічні деталі — згорнуті; формула лише там.
    expect(screen.getByTestId('document-calc-issues-details-toggle').getAttribute('aria-expanded')).toBe('false');
    expect(Array.from(panel.querySelectorAll('[data-testid="document-calc-issue"]')).some((c) => c.textContent?.includes('REGFIELD'))).toBe(false);
    expect(screen.getByTestId('document-calc-issue-open-source-document')).toBeDefined();
  });

  // ✎ docvalue-missing-message (1): у вузькій колонці інспектора (≈320 px) текст причини колапсував до одного символа в рядку
  // (бейдж і кнопки не стискаються, `nowrap`). Тепер рядок переноситься, а колонка тексту має мінімальну ширину.
  // jsdom не рахує розкладку — перевіряємо контракт стилів (як у Mantine: `--group-wrap`, інлайн `flex`).
  // Мутація: повернути `wrap="nowrap"` чи `flex: 1` — червоніє.
  it('рядок причини переноситься, а колонка тексту має мінімальну ширину (інспектор ≈ 320 px)', () => {
    show(rowsOf({ formulaErrors: [hse400(1, 'Density', 'Gas density', 'Diesel')] }), () => Promise.resolve(true));

    const cause = screen.getByTestId('document-calc-issue');
    expect(cause.style.getPropertyValue('--group-wrap')).toBe('wrap');
    const text = screen.getByTestId('document-calc-issue-title').parentElement!;
    expect(text.style.flex).toBe('1 1 12rem');
    expect(text.style.minWidth).toContain('12rem');
  });

  it('✎ F13 P2 (doc 96, жовтень): «паливо» — лише назви записів довідника, без текстових входів пошуку', () => {
    // Форма doc 96: T3_00 читає довідникову [Land_TypeFuel] (назвою — сервер), інші таблиці — текстову [TypeOfStreams].
    const streams = (row: number, stream: string): FormulaErrorIssue => ({
      ...hse400(row, 'Density0', 'Gas density at 0', stream),
      formula:
        "REGFIELD(REGFIND('LAND_HSE400_COMPOSITION', [Period].Year, [Period].Sequence, REGFIELD(REGFIND('LAND_HSE400_STREAM', [TypeOfStreams]), 'PREFIX'), 'Density0'), 'VALUE')",
      inputs: [{ tableCode: 'T1', rowKey: `S${String(row)}`, columnCode: 'TypeOfStreams', periodOffset: 0, value: stream }],
    });
    show(
      rowsOf({
        formulaErrors: [
          hse400(1, 'Density', 'Gas density', 'Diesel'),
          hse400(2, 'Density', 'Gas density', 'Gasoline'),
          // Довідниковий Id, який сервер назвою не підтвердив, — не «паливо».
          hse400(3, 'Density', 'Gas density', '39'),
          streams(4, 'Makat Gas - Макатский газ'),
          streams(5, 'Fuel Gas - Топливный газ'),
          {
            ...hse400(6, 'Density', 'Gas density', 'Diesel'),
            inputs: [
              { tableCode: 'T1', rowKey: 'LTD-A06', columnCode: 'Land_TypeFuel', periodOffset: 0, value: 'Diesel' },
              { tableCode: 'T1', rowKey: 'LTD-A06', columnCode: 'Stream', periodOffset: 0, value: 'Diesel - Дизель' },
            ],
          },
        ],
      }),
    );

    expect(screen.getByTestId('document-calc-issue-title').textContent).toContain('document.calcIssues.hse400.title (count=2)');
    const detail = screen.getByTestId('document-calc-issue-detail').textContent ?? '';
    expect(detail).toContain('Diesel, Gasoline');
    expect(detail).not.toContain('Makat');
    expect(detail).not.toContain('Дизель');
    expect(detail).not.toContain('39');
  });

  it('«Показати клітинки» відкриває першу комірку причини і розгортає деталі', async () => {
    const onOpenCell = show(rowsOf({ formulaErrors: [hse400(2, 'Density', 'Gas density', 'Diesel')] }));

    await userEvent.click(screen.getByTestId('document-calc-issue-show'));

    expect(onOpenCell).toHaveBeenCalledWith(101, 'LTD-A02', 'Density');
    expect(screen.getByTestId('document-calc-issues-details-toggle').getAttribute('aria-expanded')).toBe('true');
    // Без обробника «Відкрити HSE400» кнопки немає.
    expect(screen.queryByTestId('document-calc-issue-open-source-document')).toBeNull();
  });

  it('«Відкрити HSE400»: документа немає — панель каже про це', async () => {
    const open = vi.fn(() => Promise.resolve(false));
    show(rowsOf({ formulaErrors: [hse400(1, 'Density', 'Gas density', 'Diesel')] }), open);

    await userEvent.click(screen.getByTestId('document-calc-issue-open-source-document'));

    expect(open).toHaveBeenCalledTimes(1);
    await waitFor(() => {
      expect(screen.getByTestId('document-calc-issue-source-document-missing').textContent).toContain('year=2026');
    });
  });

  it('✎ F13 P3-2: «Відкрити HSE400» не вдалося (відмова API) — панель показує помилку', async () => {
    const open = vi.fn(() => Promise.reject(new Error('503')));
    show(rowsOf({ formulaErrors: [hse400(1, 'Density', 'Gas density', 'Diesel')] }), open);

    await userEvent.click(screen.getByTestId('document-calc-issue-open-source-document'));

    await waitFor(() => {
      expect(screen.getByTestId('document-calc-issue-source-document-failed').textContent).toContain(
        'document.calcIssues.hse400OpenFailed',
      );
    });
    expect(screen.queryByTestId('document-calc-issue-source-document-missing')).toBeNull();
  });

  it('✎ F13 P3-3: сервер обрізав перелік (formulaErrorTotal більший за покриті записами комірки) — бейдж «N+»', () => {
    show(
      rowsOf({
        formulaErrors: [hse400(1, 'Density', 'Gas density', 'Diesel'), { ...hse400(2, 'Density', 'Gas density', 'Diesel'), dependentCount: 1 }],
        formulaErrorTotal: 1200,
      }),
    );

    const badge = screen.getByTestId('document-calc-issue-count');
    expect(badge.getAttribute('data-at-least')).toBe('true');
    expect(badge.textContent).toContain('document.calcIssues.cells.other (count=3+)');
  });

  it('✎ F13 P3-3: перелік повний (сума записів = formulaErrorTotal) — точна кількість без «+»', () => {
    show(
      rowsOf({
        formulaErrors: [hse400(1, 'Density', 'Gas density', 'Diesel'), { ...hse400(2, 'Density', 'Gas density', 'Diesel'), dependentCount: 1 }],
        formulaErrorTotal: 3,
      }),
    );

    const badge = screen.getByTestId('document-calc-issue-count');
    expect(badge.getAttribute('data-at-least')).toBeNull();
    expect(badge.textContent).toContain('(count=3)');
  });

  it('✎ F13 P3-4: «бракує входів» — підказка «заповніть позначені клітинки» в рядку причини; «без правила» — ні', () => {
    show(rowsOf({ issues: [issue(1, 2, { kind: 'MissingInputs' }), issue(2, 1)] }));

    const [missing, unmatched] = screen.getAllByTestId('document-calc-issue');
    expect(missing!.getAttribute('data-kind')).toBe('missingInputs');
    expect(missing!.textContent).toContain('document.calcIssues.fillMarked');
    expect(unmatched!.getAttribute('data-kind')).toBe('unmatched');
    expect(unmatched!.textContent).not.toContain('document.calcIssues.fillMarked');
  });

  it('an input kept by month in a longer period: the row is not told to fill cells that may be filled already', () => {
    show(rowsOf({ issues: [issue(1, 2, { kind: 'InputsByMonth' })] }));

    const row = screen.getByTestId('document-calc-issue');
    expect(row.getAttribute('data-kind')).toBe('inputsByMonth');
    expect(row.textContent).toContain('document.calcIssues.inputsByMonth.title');
    expect(row.textContent).not.toContain('document.calcIssues.fillMarked');
  });

  it.each([
    ['#APPROVED', 'approvedNumber'],
    ['#NOTCALCULATED', 'notCalculated'],
    ['#YEARAPPROVED', 'yearNumber'],
  ])('fx-approved-month-mark: the mark %s of an approved month does not say that submission may be refused', (errorCode, kind) => {
    const mark: FormulaErrorIssue = {
      ...hse400(1, 'M11', 'November', ''),
      kind: 'Blocked',
      errorCode,
      formula: null,
      inputs: null,
      sourceTemplateCode: null,
    };
    show(rowsOf({ formulaErrors: [mark], formulaErrorTotal: 1 }));

    expect(screen.getByTestId('document-calc-issues').getAttribute('data-blocking')).toBe('false');
    expect(screen.getByTestId('document-calc-issue').getAttribute('data-kind')).toBe(kind);
    expect(screen.getByTestId('document-calc-issue-title').textContent).toContain(`document.calcIssues.${kind}.title`);
  });

  it('рядки поза розрахунком — причина «рядки», інформаційний тон, «Показати рядки» відкриває перший', async () => {
    const onOpenCell = show(rowsOf({ issues: [issue(1, 2), issue(1, 5)] }));

    expect(screen.getByTestId('document-calc-issues').getAttribute('data-blocking')).toBe('false');
    const cause = screen.getByTestId('document-calc-issue');
    expect(cause.getAttribute('data-kind')).toBe('unmatched');
    expect(cause.getAttribute('data-count')).toBe('2');
    expect(screen.queryByTestId('document-calc-issue-open-source-document')).toBeNull();

    await userEvent.click(screen.getByTestId('document-calc-issue-show'));
    expect(onOpenCell).toHaveBeenCalledWith(101, 'row-1-2', null);
  });

  it('інша помилка формули — окрема причина з людською назвою коду; помилки перед рядками', () => {
    show(
      rowsOf({
        issues: [issue(1, 2)],
        formulaErrors: [
          { ...hse400(1, 'Ratio', 'Ratio', '0'), formula: '[A] / [B]', errorCode: '#DIV/0', inputs: [], sourceTemplateCode: null },
          hse400(2, 'Density', 'Gas density', 'Diesel'),
        ],
      }),
    );

    expect(screen.getAllByTestId('document-calc-issue').map((c) => c.getAttribute('data-kind'))).toEqual([
      'sourceDocument',
      'formula',
      'unmatched',
    ]);
    expect(screen.getAllByTestId('document-calc-issue-title')[1]!.textContent).toContain('grid.calcError.cause.divideByZero');
  });

  // B66: помилка кроку методики і неактивні рядки — свої причини панелі; неактивні рахуються кількістю підсумку, а не
  // кількістю записів. Мутація: `cause.count += group.rows.length` замість `groupRowCount` — червоніє лічильник 40.
  it('B66: помилка кроку і неактивні рядки — окремі причини з кількістю рядків, неактивні останніми', () => {
    show(
      rowsOf({
        issues: [
          issue(1, 2, { kind: 'RowInactive', affectedCount: 40 }),
          issue(1, 3, { kind: 'StepError', stepCode: 'Total', errorCode: '#VALUE', affectedCount: 1 }),
          issue(1, 4, { kind: 'StepError', stepCode: 'Total', errorCode: '#VALUE', affectedCount: 1 }),
        ],
      }),
    );

    const causes = screen.getAllByTestId('document-calc-issue');
    expect(causes.map((c) => [c.getAttribute('data-kind'), c.getAttribute('data-count')])).toEqual([
      ['stepError', '2'],
      ['inactive', '40'],
    ]);
    const titles = screen.getAllByTestId('document-calc-issue-title').map((t) => t.textContent ?? '');
    expect(titles[0]).toContain('document.calcIssues.stepError.title');
    expect(titles[1]).toContain('document.calcIssues.inactive.title');
  });

  it('проблем немає — панелі немає', () => {
    show(rowsOf({}));

    expect(screen.queryByTestId('document-calc-issues')).toBeNull();
  });
});
