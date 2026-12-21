import { describe, it, expect, beforeEach } from 'vitest';
import { DefaultColumnWidth, widthsFromEvent } from '../columnWidths';
import { applyDensity, density, rowHeight, setDensity } from '@/shared/theme/preferences';

beforeEach(() => {
  localStorage.clear();
});

// ⚠ Saving widths (server + cache, `D-201`) is verified by
// `features/preferences/__tests__/columnWidthsSync.test.tsx` and
// `DocumentGrid.columnWidths.test.tsx`; here — only the default width.
describe('Типова ширина колонки (ФВ-14.29)', () => {
  it('ФВ-14.29: без збереженого значення колонка бере додатну типову ширину', () => {
    expect(DefaultColumnWidth).toBeGreaterThan(0);
  });
});

describe('Розбір події зміни ширини', () => {
  it('бере код колонки і розмір', () => {
    expect(widthsFromEvent({ 0: { prop: 'volume', size: 200 } })).toEqual({ volume: 200 });
  });

  it('ігнорує колонки без коду або без розміру', () => {
    expect(widthsFromEvent({ 0: { prop: 'volume' }, 1: { size: 100 }, 2: null })).toEqual({});
  });

  it('не падає на несподіваній формі події', () => {
    // ⛔ The event is typed as an arbitrary dictionary: a mistake here is silent —
    // widths are simply not saved, and nobody will find the cause.
    expect(widthsFromEvent(undefined)).toEqual({});
    expect(widthsFromEvent('рядок')).toEqual({});
  });
});

describe('Щільність переживає перезавантаження (ФВ-14.14)', () => {
  it('ФВ-14.14: за замовчуванням щільна', () => {
    expect(density()).toBe('compact');
  });

  it('вибір зберігається', () => {
    setDensity('comfortable');

    expect(density()).toBe('comfortable');
    expect(rowHeight('comfortable')).toBeGreaterThan(rowHeight('compact'));
  });

  it('застосовується атрибутом кореня, а не перерендером таблиць', () => {
    applyDensity('comfortable');

    // ⛔ Specifically an attribute: density affects all fifteen views, and missing
    // it in one would mean the screen "almost" switched.
    //
    // ⛔ `UI-03`: there used to be an assertion here about an INLINE `--ecr-row-height`
    // on `<html>`. The inline was removed deliberately — it won the cascade, i.e. the
    // real source of the height was the number from `theme.ts`, and the three `tokens.css`
    // variables were decoration (remove them and nothing changes).
    // Now there is one source: the attribute selects the variable set in `tokens.css`.
    //
    // ⚠ That these variables really give a different COMPUTED row height of the table and
    // the grid is proven by `shared/theme/__tests__/density.test.tsx` and
    // `features/grid/__tests__/density.test.tsx`; here — only that the choice
    // reaches the document root.
    expect(document.documentElement.dataset['ecrDensity']).toBe('comfortable');

    applyDensity('compact');
    expect(document.documentElement.dataset['ecrDensity']).toBe('compact');
  });
});
