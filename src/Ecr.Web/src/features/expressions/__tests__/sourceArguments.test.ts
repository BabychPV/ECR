import { describe, expect, it } from 'vitest';
import type { ExpressionMetadataDto } from '@/api/types';
import { suggestionsAt } from '../completion';
import { sourceArgumentAt, sourceArgumentOptions, type SourceTemplateOption } from '../sourceArguments';
import { scriptCompletions } from '../../methodologyScript/scriptCompletion';

/**
 * ✎ hse400-direct-ref P1 (AC-5, human 30.11: "via a select in the editor"): choosing `DOCVALUE` arguments - source template →
 * the table of its current version → row - in the EXISTING autocompletions of template formulas and methodology scripts.
 *
 * Mutation proof: in `completionAt` move `sourceArgumentAt` AFTER the "inside a string" check - the formula
 * tests go red (there are no hints in the literal any more).
 */

const sources: SourceTemplateOption[] = [
  {
    code: 'HSE400',
    tables: [
      { code: 'FG_Internal', rows: ['Density20', 'H2S_V2', 'Vddg'] },
      { code: 'LPG_HMB', rows: ['Density20'] },
    ],
  },
];

const metadata: ExpressionMetadataDto = {
  functions: [{ name: 'DOCVALUE', minArgs: 3, maxArgs: 3, acceptsRange: false, resultType: 'Number', tier: 'Core' }],
  constants: [],
  formulas: [],
  arguments: [],
  headers: [],
  sources: sources.map((t) => ({ code: t.code, tables: t.tables.map((x) => ({ code: x.code, rows: [...x.rows] })) })),
};

function labels(text: string): string[] {
  return (suggestionsAt(text, text.length, { dialect: 'Template', metadata })?.items ?? []).map((i) => i.label);
}

describe('аргумент DOCVALUE під курсором', () => {
  it('розпізнає шаблон, таблицю й рядок у будь-яких лапках', () => {
    expect(sourceArgumentAt("DOCVALUE('HS")).toEqual({ index: 0, typed: 'HS', template: undefined, table: undefined });
    expect(sourceArgumentAt("1 + DOCVALUE('HSE400', 'FG")).toMatchObject({ index: 1, typed: 'FG', template: 'HSE400' });
    expect(sourceArgumentAt('DOCVALUE("HSE400", "FG_Internal", "De')).toMatchObject({
      index: 2,
      typed: 'De',
      template: 'HSE400',
      table: 'FG_Internal',
    });
  });

  it('обчислена таблиця чи курсор поза літералом — без підказок', () => {
    expect(sourceArgumentAt("DOCVALUE('HSE400', [Stream], 'De")).toBeNull();
    expect(sourceArgumentAt("DOCVALUE('HSE400', ")).toBeNull();
    expect(sourceArgumentAt("REGFIND('LAND")).toBeNull();
    expect(sourceArgumentAt("DOCVALUE('HSE400', 'FG_Internal', 'Density20') + 'x")).toBeNull();
  });

  it('варіанти — з метаданих сервера, без регістру', () => {
    expect(sourceArgumentOptions({ index: 0, typed: 'h' }, sources)).toEqual(['HSE400']);
    expect(sourceArgumentOptions({ index: 1, typed: '', template: 'hse400' }, sources)).toEqual(['FG_Internal', 'LPG_HMB']);
    expect(sourceArgumentOptions({ index: 2, typed: 'd', template: 'HSE400', table: 'fg_internal' }, sources)).toEqual([
      'Density20',
    ]);
    expect(sourceArgumentOptions({ index: 1, typed: '', template: 'LAND' }, sources)).toEqual([]);
  });
});

describe('редактор формул шаблону', () => {
  it('у літералі DOCVALUE пропонує шаблон, таблицю, рядок', () => {
    expect(labels("DOCVALUE('")).toEqual(['HSE400']);
    expect(labels("DOCVALUE('HSE400', 'L")).toEqual(['LPG_HMB']);
    expect(labels("DOCVALUE('HSE400', 'FG_Internal', '")).toEqual(['Density20', 'H2S_V2', 'Vddg']);
  });

  it('у звичайному рядку підказок, як і досі, немає', () => {
    expect(suggestionsAt("IF([A] = 'x", 11, { dialect: 'Template', metadata })).toBeNull();
  });
});

describe('редактор скрипта методології', () => {
  it('у літералі DOCVALUE пропонує рядки таблиці', () => {
    const text = 'output X : t = DOCVALUE("HSE400", "FG_Internal", "H';
    const items = scriptCompletions({
      text,
      offset: text.length,
      outline: null,
      tables: [],
      functions: [],
      headerFields: [],
      sourceTemplates: sources,
    });

    expect(items.map((i) => i.label)).toEqual(['H2S_V2']);
    expect(items[0]?.insertText).toBe('H2S_V2');
  });
});
