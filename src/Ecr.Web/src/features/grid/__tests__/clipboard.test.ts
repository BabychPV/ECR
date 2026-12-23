import { describe, it, expect } from 'vitest';
import { planPaste } from '@/features/grid/clipboard';
import { parseNumber } from '@/features/grid/numberReading';
import { parseClipboard } from '@/features/grid/tsvClipboard';
import { toClipboard } from '@/features/grid/tsvCopy';

/**
 * Paste from the Excel clipboard — FQ-1 criterion #3 and the most frequent reason a
 * grid library is unsuitable.
 */
describe('Вставка з буфера Excel', () => {
  it('ФВ-3.3: розбирає багатоклітинний буфер із табуляціями і переносами рядків', () => {
    const matrix = parseClipboard('1\t2\t3\r\n4\t5\t6\r\n');

    expect(matrix).toEqual([
      ['1', '2', '3'],
      ['4', '5', '6'],
    ]);
  });

  it('розпізнає десяткову кому в локалі користувача', () => {
    expect(parseNumber('12,5')).toBe(12.5);
    expect(parseNumber('12.5')).toBe(12.5);
    expect(parseNumber('1 234,56')).toBe(1234.56);

    // ⛔ Text stays text: "н/д" does not become zero. A zero here would read as a
    // measurement that was never taken.
    expect(parseNumber('н/д')).toBeNull();
    expect(parseNumber('')).toBeNull();
  });

  it('ФВ-14.4: вставка 500×60 не блокує UI довше за 200 мс', () => {
    const rows = Array.from({ length: 500 }, (_, r) =>
      Array.from({ length: 60 }, (_, c) => String(r * 60 + c)).join('\t'),
    ).join('\n');

    const rowKeys = Array.from({ length: 500 }, (_, r) => `R${r}`);
    const columnCodes = Array.from({ length: 60 }, (_, c) => `C${c}`);

    const paste = () => planPaste(parseClipboard(rows), rowKeys, columnCodes, { rowIndex: 0, columnIndex: 0 }, () => null);

    // ⚠ A single measurement in CI was flaky (threshold 200 ms, locally ~5-40 ms): it picked up
    // a cold JIT and foreign pauses (GC, other vitest workers on the same core) - runner noise, not
    // the cost of the paste. Hence: warm-up (not measured), then the MEDIAN of five measurements. The threshold is the
    // same, 200 ms; a slow implementation exceeds it in every measurement, so the median catches it.
    expect(paste().targets).toHaveLength(500 * 60);

    const samples: number[] = [];
    for (let i = 0; i < 5; i++) {
      const started = performance.now();
      const plan = paste();
      samples.push(performance.now() - started);
      expect(plan.targets).toHaveLength(500 * 60);
    }

    const median = [...samples].sort((a, b) => a - b)[2] ?? Number.POSITIVE_INFINITY;
    expect(median, `заміри, мс: ${samples.map((ms) => ms.toFixed(1)).join(', ')}`).toBeLessThan(200);
  });

  it('вставка у read-only комірки відхиляє ВЕСЬ батч і показує перелік заборонених', () => {
    // ⛔ Partial application is forbidden at the API level (B04 §2.3), and the UI must not
    // imitate it: the user would see that it "pasted" and would not notice
    // that half of the numbers did not get in.
    const matrix = parseClipboard('1\t2\n3\t4');

    const plan = planPaste(
      matrix,
      ['R1', 'R2'],
      ['C1', 'C2'],
      { rowIndex: 0, columnIndex: 0 },
      (_row, column) => (column === 'C2' ? 'Комірку рахує система.' : null),
    );

    expect(plan.targets).toEqual([]);
    expect(plan.rejected).toHaveLength(2);
    expect(plan.rejected[0]?.columnCode).toBe('C2');
    expect(plan.rejected[0]?.reason).toContain('рахує система');
    expect(plan.rejected[0]?.kind).toBe('guard');
  });

  it('копіювання у буфер дає формат, який приймає Excel', () => {
    const text = toClipboard([
      ['1', '2'],
      ['3', '4'],
    ]);

    expect(text).toBe('1\t2\n3\t4\n');

    // The trailing line break is mandatory: without it Excel pastes the last
    // row into the current cell instead of the next one.
    expect(text.endsWith('\n')).toBe(true);
  });

  it('буфер, більший за сітку, обрізається, а не створює рядків', () => {
    const matrix = parseClipboard('1\t2\t3\n4\t5\t6\n7\t8\t9');

    const plan = planPaste(matrix, ['R1', 'R2'], ['C1'], { rowIndex: 0, columnIndex: 0 }, () => null);

    expect(plan.targets).toHaveLength(2);
  });
});
