import { describe, expect, it, vi } from 'vitest';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { warningKind } from '../bindingModel';
import { warningText } from '../bindingText';

vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, unknown>) => (params === undefined ? key : `${key} ${JSON.stringify(params)}`),
}));

/**
 * CL-30 (F13 PM-10b): кожне попередження прив'язки показується текстом КАТАЛОГУ, а не сирим текстом сервера.
 * `binding.warning.periodClosed` (`PermitBindingService`) не мав ні випадку на клієнті, ні ключа в сіді.
 * Каталог тестів читає сід (`a11yFixtures.Catalog`), тож ключ без рядка сіду тут червоний. Повноту «кожен випадок -
 * ключ у en/ru/kz» тримає сторож `seedKeys.test.ts`.
 */

describe('тексти попереджень прив’язки (CL-30)', () => {
  it('«період закрито» сервера - свій випадок і свій текст каталогу', () => {
    const kind = warningKind({ code: 'binding.warning.periodClosed', text: 'Період закрито: рядки з дозволу не створено.' });
    expect(kind).toBe('periodClosed');
    expect(warningText(kind)).toBe('permits.sheetBinding.warning.periodClosed');
    expect(Catalog['permits.sheetBinding.warning.periodClosed']).toBe('The period is closed, so no rows were created from the permit.');
  });

  it('approved months: the text names how many cells and which months; without them the general text stays', () => {
    const args = { count: '2', months: '02.2026' };
    expect(warningText('approvedMonths', args)).toBe('permits.sheetBinding.warning.approvedMonthsNamed {"count":"2","months":"02.2026"}');
    expect(warningText('approvedMonths')).toBe('permits.sheetBinding.warning.approvedMonths');
    expect(warningText('approvedMonths', null)).toBe('permits.sheetBinding.warning.approvedMonths');
    expect(Catalog['permits.sheetBinding.warning.approvedMonthsNamed']).toContain('{months}');
  });

  it('rows whose shared values do not show yet: the text says how many, which month keeps them and what to do', () => {
    const kind = warningKind({ code: 'binding.warning.firstMonthHeld', text: 'x' });
    expect(warningText(kind, { count: '2', month: '01.2026' })).toBe('permits.sheetBinding.warning.firstMonthHeld {"count":"2","month":"01.2026"}');
    expect(Catalog['permits.sheetBinding.warning.firstMonthHeld']).toContain('{month}');
  });

  it('approved months: the sheet is named in the language of the reader when the server sent that name', () => {
    const args = { count: '2', months: 'Pumps: 02.2026', 'months@en': 'Pumps (language of the reader): 02.2026' };
    expect(warningText('approvedMonths', args)).toContain('Pumps (language of the reader): 02.2026');
  });
});
