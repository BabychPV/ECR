import { describe, expect, it, vi } from 'vitest';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import {
  fieldLabel,
  parsePeriodParam,
  periodOptions,
  usageHref,
  usageKey,
  wherePrimary,
  whereSecondary,
} from '../usageModel';
import { cellItem, headerItem, historyItem } from './usageFixtures';

/**
 * Модель вкладки «Used in» (PERMIT-USAGE): адреса місця, підписи «де»/«поле», фільтр періоду. Тексти — справжні, із сіду.
 *
 * Мутаційні докази (виконано вручну, відновлено): у `usageHref` без `sheet` у параметрах валиться «комірка веде на
 * період, аркуш і таблицю»; у `usageKey` без `rowKey` валиться «два рядки однієї колонки — різні ключі»; у
 * `periodOptions` сортування `a - b` валить «від нового до старого».
 */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) =>
    (Catalog[key] ?? `⟦${key}⟧`).replace(/\{(\w+)\}/g, (match, name: string) =>
      params !== undefined && name in params ? String(params[name]) : match,
    ),
}));

describe('usageModel', () => {
  it('шапка веде на документ без параметрів; комірка — на період, аркуш і таблицю', () => {
    expect(usageHref(headerItem())).toBe('/documents/2');
    expect(usageHref(cellItem())).toBe('/documents/2?periodKey=202606&sheet=WATER&table=USE');
  });

  it('коди з пробілами й символами кодуються в адресі', () => {
    expect(usageHref(cellItem({ sheetCode: 'A B', tableCode: 'T&1' }))).toBe('/documents/2?periodKey=202606&sheet=A+B&table=T%261');
  });

  it('«де»: шапка — «Document header»; комірка — «аркуш · таблиця» і «Row N»', () => {
    expect(wherePrimary(headerItem())).toBe('Document header');
    expect(whereSecondary(headerItem())).toBeNull();
    expect(wherePrimary(cellItem())).toBe('Water · Water use');
    expect(whereSecondary(cellItem())).toBe('Row 3');
  });

  it('порядок рядка від 0: перший рядок — «Row 1»', () => {
    expect(whereSecondary(cellItem({ rowOrdinal: 0 }))).toBe('Row 1');
  });

  it('без назв аркуша й таблиці — коди; без номера рядка — ключ рядка', () => {
    const bare = cellItem({ sheetNameL10n: null, tableNameL10n: { en: '' }, rowOrdinal: null });
    expect(wherePrimary(bare)).toBe('WATER · USE');
    expect(whereSecondary(bare)).toBe('R3');
  });

  it('підпис поля мовою користувача, без підпису — код', () => {
    expect(fieldLabel(headerItem())).toBe('Permit number');
    expect(fieldLabel(cellItem({ fieldLabelL10n: {} }))).toBe('PCOL');
  });

  it('два рядки однієї колонки — різні ключі; шапка і комірка того самого документа — теж', () => {
    const keys = new Set([usageKey(cellItem()), usageKey(cellItem({ rowKey: 'R4', rowOrdinal: 3 })), usageKey(headerItem())]);
    expect(keys.size).toBe(3);
  });

  // B128c. Мутації (виконано вручну, відновлено): прибрати `validFrom` з `usageKey` — червоніє перший (дубль React-ключа);
  // у `usageHref` брати лише `item.periodKey` — червоніє другий.
  it('два записи історії однієї цілі з різними датами — різні ключі', () => {
    expect(usageKey(historyItem({ validFrom: '2026-06-10' }))).not.toBe(usageKey(historyItem({ validFrom: '2026-06-20' })));
  });

  // B136. Мутації (виконано вручну, відновлено): повернути місяць `validFrom` замість `linkPeriodKey` — червоніють перший і
  // третій; поставити `linkPeriodKey` перед фільтром — червоніє другий.
  it('сегмент історії рядка: період адреси — фільтра, без фільтра — linkPeriodKey сервера, а не місяць validFrom; шапка — лише документ', () => {
    expect(usageHref(historyItem({ validFrom: '2026-05-10', linkPeriodKey: 202606 }))).toBe('/documents/2?periodKey=202606&sheet=WATER&table=USE');
    expect(usageHref(historyItem({ validFrom: '2026-05-10', linkPeriodKey: 202607 }), 202606)).toBe('/documents/2?periodKey=202606&sheet=WATER&table=USE');
    expect(usageHref(historyItem({ validFrom: '2026-05-10', linkPeriodKey: null }))).toBe('/documents/2?sheet=WATER&table=USE');
    expect(usageHref(historyItem({ periodKey: 202607 }), 202606)).toBe('/documents/2?periodKey=202607&sheet=WATER&table=USE');
    expect(usageHref(historyItem({ tableCode: null, sheetCode: null }), 202606)).toBe('/documents/2');
  });

  it('варіанти періоду — унікальні, без шапки (null), від нового до старого', () => {
    const options = periodOptions([
      headerItem(),
      cellItem({ periodKey: 202605 }),
      cellItem({ periodKey: 202606 }),
      cellItem({ periodKey: 202606, rowKey: 'R4' }),
    ], (key) => `name of ${String(key)}`);
    expect(options.map((option) => option.value)).toEqual(['202606', '202605']);
    expect(options[0]?.label).toMatch(/2026/);
  });

  it('one key that is a month in one project and a quarter in another has both names, each once', () => {
    const names: Record<string, string> = { MONTHS: 'February 2026', QUARTERS: 'Q2 2026' };
    const options = periodOptions(
      ['MONTHS', 'QUARTERS', 'MONTHS'].map((projectCode) => cellItem({ periodKey: 202602, projectCode })),
      (_key, project) => (project !== null && 'projectCode' in project ? (names[project.projectCode as string] ?? '') : ''),
    );
    expect(options).toEqual([{ value: '202602', label: 'February 2026 / Q2 2026' }]);
  });

  it('період з адреси — лише ціле; інакше фільтра немає', () => {
    expect(parsePeriodParam('202606')).toBe(202606);
    expect(parsePeriodParam(null)).toBeNull();
    expect(parsePeriodParam('abc')).toBeNull();
    expect(parsePeriodParam('2026-06')).toBeNull();
  });
});
