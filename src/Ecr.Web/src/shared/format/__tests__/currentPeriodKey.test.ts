import { afterEach, describe, expect, it, vi } from 'vitest';
import { currentPeriodKey } from '@/shared/format/currentPeriodKey';

/**
 * Поточний період за UTC-календарем (три сторінки брали його однаковими копіями). Пояс у тесті задати не можна
 * (`vmThreads`), тож межу місяця перевіряємо моментами, однозначними в UTC.
 */
describe('currentPeriodKey', () => {
  afterEach(() => {
    vi.useRealTimers();
  });

  it('повертає рік*100 + місяць за UTC', () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-10-15T12:00:00Z'));

    expect(currentPeriodKey()).toBe(202610);
  });

  it('межу місяця й року рахує за UTC', () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-12-31T23:59:59Z'));
    expect(currentPeriodKey()).toBe(202612);

    vi.setSystemTime(new Date('2027-01-01T00:00:00Z'));
    expect(currentPeriodKey()).toBe(202701);
  });
});
