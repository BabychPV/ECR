import { describe, expect, it } from 'vitest';
import type { ExpressionMetadataDto } from '@/api/types';
import { completionAt, completionsFor, signatureOf } from '../completion';

/**
 * Autocompletion of `CST.`, `!`, `@`, `HDR.` (`FR-9.15a`).
 *
 * ⚠ Pure functions are tested, not the editor. Rendering a heavy component in
 * jsdom takes minutes (`D1-12`), and a test through Monaco would be the first to be disabled. What is
 * checked here is exactly what breaks: which prefix is recognised and what it
 * offers.
 */

const metadata: ExpressionMetadataDto = {
  functions: [
    { name: 'SUM', minArgs: 1, maxArgs: null, acceptsRange: true, resultType: 'Number', tier: 'Core' },
    { name: 'ROUND', minArgs: 2, maxArgs: 2, acceptsRange: false, resultType: 'Number', tier: 'Core' },
    {
      name: 'SUBSTANCE',
      minArgs: 1,
      maxArgs: 1,
      acceptsRange: false,
      resultType: 'Number',
      tier: 'Extension',
    },
  ],
  constants: [{ name: 'EF_CO2', unit: 'kg_per_t', note: 'Fuel' }],
  formulas: [{ name: 'BaseEmission', unit: 'kg', note: null }],
  arguments: [{ name: 'FuelConsumption', unit: 't', note: 'Decimal' }],
  headers: [{ name: 'Train', unit: null, note: null }],
  sources: [],
};

describe('що доповнюється в позиції', () => {
  it.each([
    ['CST.', 'constant'],
    ['HDR.', 'header'],
    ['!', 'formula'],
    ['@', 'argument'],
  ])('префікс «%s» розпізнається як %s', (prefix, kind) => {
    const text = `1 + ${prefix}`;

    expect(completionAt(text, text.length)?.kind).toBe(kind);
  });

  it('the document header is offered in a template formula and not in a methodology', () => {
    expect(completionAt('1 + HDR.', 8, 'Template')?.kind).toBe('header');
    expect(completionAt('1 + HDR.', 8, 'Methodology')).toBeNull();
  });

  it('уже набране ім’я віддається окремо — за ним фільтрують перелік', () => {
    const context = completionAt('@Fuel', 5);

    expect(context).toEqual({ kind: 'argument', replaceFrom: 1, typed: 'Fuel' });
  });

  it('порожнє місце пропонує функції', () => {
    // ⚠ The list must open on Ctrl+Space at an empty place, not only
    // after the first letter: otherwise only someone who already knows about
    // autocompletion would discover it.
    expect(completionAt('', 0)?.kind).toBe('function');
  });

  it('усередині рядкового літерала не доповнюється нічого', () => {
    // ⛔ `'@Fuel'` is TEXT, not a reference. Substituting an argument name
    // there would silently corrupt the constant the user is just typing.
    expect(completionAt("'@Fuel", 6)).toBeNull();
  });

  it('подвоєна лапка закриває літерал, а не відкриває новий', () => {
    // ⛔ `''` is the only way to escape a quote in our language (`02b` §1).
    // A naive odd/even count would break exactly here and treat the rest of
    // the expression as text — i.e. silently disable completion to the end of the line.
    const text = "'don''t' + @";

    expect(completionAt(text, text.length)?.kind).toBe('argument');
  });
});

describe('склад переліку', () => {
  it('символи беруться зі свого виду', () => {
    const items = completionsFor({ kind: 'constant', replaceFrom: 0, typed: '' }, metadata);

    expect(items.map((i) => i.insert)).toEqual(['EF_CO2']);
    expect(items[0]?.detail).toBe('kg_per_t');
  });

  it('набране ім’я звужує перелік без огляду на регістр', () => {
    const items = completionsFor({ kind: 'function', replaceFrom: 0, typed: 'su' }, metadata);

    expect(items.map((i) => i.insert)).toEqual(['SUBSTANCE', 'SUM']);
  });

  it('ярус приходить із сервера і доїжджає до варіанта підстановки', () => {
    // ⛔ `Extension` means "the current engine cannot do this": in a version with
    // `NumericMode = Legacy` an expression with such a function will not be published
    // (`ECR-CALC-0433`). The mark is drawn by the provider registration place, but
    // KNOWLEDGE of the tier must reach here from the server — otherwise the editor would
    // invent it from a hard-coded list.
    const items = completionsFor({ kind: 'function', replaceFrom: 0, typed: '' }, metadata);

    expect(items.find((i) => i.insert === 'SUBSTANCE')?.tier).toBe('Extension');
    expect(items.find((i) => i.insert === 'SUM')?.tier).toBe('Core');
  });

  it('без метаданих перелік порожній, а не вигаданий', () => {
    // ⛔ Empty until the server has answered. A hard-coded fallback list would mean
    // a second truth about the language composition: it would survive a change on the server and start
    // suggesting what is no longer there.
    expect(completionsFor({ kind: 'function', replaceFrom: 0, typed: '' }, undefined)).toEqual([]);
  });
});

describe('підказка сигнатури', () => {
  it('агрегат оголошує, що приймає діапазон', () => {
    // ⚠ `SUM([7001001:7001005])` is the main form of an aggregate call in a template.
    // A hint that is silent about the range would teach passing cells one by one
    // — i.e. exactly the form the whole migration from Excel moves away from.
    expect(signatureOf(metadata.functions[0]!)).toBe('SUM(range | number, …)');
  });

  it('функція з двома обов’язковими аргументами показує обидва', () => {
    expect(signatureOf(metadata.functions[1]!)).toBe('ROUND(arg1, arg2)');
  });
});
