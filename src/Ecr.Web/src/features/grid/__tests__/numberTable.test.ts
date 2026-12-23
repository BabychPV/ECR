import { describe, expect, it } from 'vitest';
import { readNumber } from '../numberReading';

/**
 * T2-10: the same TABLE as on the server (`CultureNumberTableTests`): the client paste reads a row the same way.
 * ⚠ The only divergence from the server is mixed separators: the client takes the last one as decimal (1234.5), while the server is
 * stricter (2026-09-29: refusal). It was so BEFORE T2-10 and has not changed; the client sends canonical 1234.5.
 * This is the pre-T2-10 behavior — it has not changed (only `.5`/`-.5` and `1 2` changed).
 * en: comma — thousands; ru/kk: comma — decimal, thousands — space.
 */
type Row = [locale: string, text: string, expected: { kind: 'number'; text: string } | { kind: 'text' } | { kind: 'ambiguous' }];

const table: Row[] = [
  ['en', '1 234,5', { kind: 'number', text: '1234.5' }],
  ['ru', '1 234,5', { kind: 'number', text: '1234.5' }],
  ['kk', '1 234,5', { kind: 'number', text: '1234.5' }],

  ['en', '1,234.5', { kind: 'number', text: '1234.5' }],
  ['ru', '1,234.5', { kind: 'number', text: '1234.5' }], // server is stricter: refusal
  ['kk', '1,234.5', { kind: 'number', text: '1234.5' }], // server is stricter: refusal

  ['en', '1.234,5', { kind: 'number', text: '1234.5' }], // server is stricter: refusal
  ['ru', '1.234,5', { kind: 'number', text: '1234.5' }], // server is stricter: refusal
  ['kk', '1.234,5', { kind: 'number', text: '1234.5' }], // server is stricter: refusal

  ['en', '1.234', { kind: 'number', text: '1.234' }],
  ['ru', '1.234', { kind: 'number', text: '1.234' }],
  ['kk', '1.234', { kind: 'number', text: '1.234' }],

  ['en', '1,234', { kind: 'ambiguous' }],
  ['ru', '1,234', { kind: 'number', text: '1.234' }],
  ['kk', '1,234', { kind: 'number', text: '1.234' }],
];

describe('readNumber: таблиця за мовою (клієнт = сервер)', () => {
  it.each(table)('%s «%s»', (locale, text, expected) => {
    const reading = readNumber(text, locale);

    expect(reading.kind).toBe(expected.kind);
    if (expected.kind === 'number' && reading.kind === 'number') {
      expect(reading.text).toBe(expected.text);
    }
  });
});
