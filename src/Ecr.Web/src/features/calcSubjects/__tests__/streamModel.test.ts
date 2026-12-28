import { afterEach, describe, expect, it, vi } from 'vitest';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import type { UnitRef } from '@/api/types';
import { loadCatalog, setLanguage } from '@/shared/i18n';
import { chainOf, describeCron, displayUnit, emptyStream, fillViewColumns, groupResultRows } from '../streamModel';

const step = (name: string, count: number, label: string | null = null, message: string | null = null) => ({ step: name, count, label, message });

afterEach(() => vi.unstubAllGlobals());

describe('integ-calc-pi-4: модель потоку', () => {
  it('chainOf: перший крок без даних — zero, наступний — idle; недоступні кроки позначені', () => {
    const chain = chainOf({
      subjectId: 1,
      steps: [step('source', 10, 'Succeeded'), step('stored', 0), step('results', 0), step('rejectedRows', 0)],
    });
    expect(chain.map((c) => [c.key, c.state, c.available])).toEqual([
      ['source', 'ok', true],
      ['receive', 'zero', true],
      ['calc', 'idle', true],
      ['permit', 'off', false],
      ['datasets', 'off', false],
    ]);
  });

  it('chainOf: Failed — error; відкинуті слоти — warn; відхилені рядки — warn; кроки сервера з дозволом — доступні', () => {
    expect(chainOf({ subjectId: 1, steps: [step('source', 0, 'Failed')] })[0]?.state).toBe('error');
    const warn = chainOf({
      subjectId: 1,
      steps: [step('source', 5, 'Succeeded'), step('stored', 5), step('slotsDropped', 2), step('results', 5), step('rejectedRows', 1), step('permitMatched', 4)],
    });
    expect(warn.map((c) => c.state)).toEqual(['ok', 'warn', 'warn', 'ok', 'off']);
    expect(warn[3]?.available).toBe(true);
  });

  it('fx-live-b72-meds AC-1: новий синк іде — крок «Джерело» не error; без нього — error, прийом лишається warn', () => {
    const failed = { subjectId: 1, steps: [step('source', 0, 'Failed'), step('stored', 5), step('results', 5)] };
    expect(chainOf(failed)[0]?.state).toBe('error');
    const running = chainOf(failed, undefined, true);
    expect(running[0]?.state).toBe('syncing');
    expect(running[1]?.state).toBe('warn');
  });

  // ✎ all1217-pi-data-flow (human defect 17.12, FLERT_CONT_SG_PI): the first sync is running, nothing stored yet — no
  // «No data reaches it» but «Synchronising…»; after the sync (not active) — as before.
  it('AC-0: перший синк іде — кроки без даних «syncing», а не idle', () => {
    const first = { subjectId: 19, steps: [step('source', 0, 'Never'), step('stored', 0), step('results', 0)] };
    expect(chainOf(first, undefined, true).map((c) => c.state)).toEqual(['syncing', 'syncing', 'syncing', 'off', 'off']);
    expect(chainOf(first).map((c) => c.state)).toEqual(['idle', 'idle', 'idle', 'off', 'off']);
  });

  it('AC-U: будь-який потік з даними — синк, що йде, не чіпає ok/warn/zero збереженого', () => {
    const stream = { subjectId: 3, steps: [step('source', 7, 'Succeeded'), step('stored', 7), step('results', 0)] };
    expect(chainOf(stream, undefined, true).map((c) => c.state)).toEqual(['syncing', 'ok', 'zero', 'off', 'off']);
  });

  it('groupResultRows зводить виходи за ключем рядка у порядку появи', () => {
    const r = (key: string | null, code: string) => ({ sourceRowKey: key, outputCode: code, value: '1', unitId: 1, methodologyVersionId: 1 });
    const groups = groupResultRows([r('A', 'X'), r('B', 'X'), r('A', 'Y')]);
    expect(groups.map((g) => [g.key, g.outputs.map((o) => o.outputCode)])).toEqual([
      ['A', ['X', 'Y']],
      ['B', ['X']],
    ]);
  });

  it('fillViewColumns додає лише відсутні колонки і слоти, без дублів', () => {
    const base = { ...emptyStream(), slots: [{ name: 'S1', dataType: 'Text' }], viewColumns: [{ columnName: 'a', dataType: 'Text', isVisible: true, kind: 'Input', sourceName: 'A' }] };
    const filled = fillViewColumns(base, ['A', 'B']);
    expect(filled.map((c) => c.sourceName)).toEqual(['A', 'B', 'S1']);
  });

  it('describeCron: типові форми словами, решта — власний розклад', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ languageCode: 'en', revision: 1, strings: Catalog }), { status: 200, headers: { 'Content-Type': 'application/json' } })));
    await loadCatalog('en', 'private');
    expect(describeCron(null)).toBeNull();
    expect(describeCron('0 3 * * *')).toBe('Every day at 03:00');
    expect(describeCron('*/15 * * * *')).toBe('Every 15 minutes');
    expect(describeCron('0 0 1 1 *')).toBe('Custom schedule: 0 0 1 1 *');
  });
});

describe('fx-live-b70-meds: ланцюг потоку з невдалим останнім синком', () => {
  it('рядки збережені, останній синк Failed — «Отримання» одержано з попередженням, а не «дані не доходять»', () => {
    const chain = chainOf({
      subjectId: 1,
      steps: [step('source', 0, 'Failed'), step('stored', 1376), step('results', 1376), step('rejectedRows', 0)],
    });
    expect(chain.map((c) => c.state)).toEqual(['error', 'warn', 'ok', 'off', 'off']);
  });

  it('рядків немає і синк Failed — «Отримання» лишається idle', () => {
    const chain = chainOf({ subjectId: 1, steps: [step('source', 0, 'Failed'), step('stored', 0)] });
    expect(chain[1]?.state).toBe('idle');
  });

  it('одиниця «one» (безрозмірна) у результатах не показується; решта — як є', () => {
    expect(displayUnit('one')).toBe('');
    expect(displayUnit('t')).toBe('t');
    expect(displayUnit('kg_per_m3')).toBe('kg/m³');
    expect(displayUnit(undefined)).toBe('');
  });

  it('F310: a unit is shown by its symbol in the language of the page, one that is not in the catalogue by its code', () => {
    const units = [{ id: 2, code: 'kW', dimensionCode: 'Power', dimensionId: 21, symbolL10n: { en: 'kW', ru: '\u043a\u0412\u0442', kz: '\u043a\u0412\u0442' } }] as unknown as UnitRef[];
    try {
      setLanguage('ru');
      expect(displayUnit('kW', units)).toBe('\u043a\u0412\u0442');
      expect(displayUnit('m2', units)).toBe('m²');
      expect(displayUnit('one', units)).toBe('');
    } finally {
      setLanguage('en');
    }
  });
});
