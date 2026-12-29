import { afterEach, describe, expect, it, vi } from 'vitest';
import { formatDateTime, formatTime } from '@/shared/format';
import { readTime } from '@/shared/ui/NotReadAgain';
import { readSeedSql } from '@/test/seedSql';

afterEach(() => {
  vi.useRealTimers();
});

describe('the time of the last reading (F322)', () => {
  it('is an hour for today and has the date for another day', () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date(2026, 4, 2, 9, 0));
    const today = new Date(2026, 4, 2, 8, 5);
    const yesterday = new Date(2026, 4, 1, 23, 55);

    expect(readTime(today.getTime())).toBe(formatTime(today));
    expect(readTime(yesterday.getTime())).toBe(formatDateTime(yesterday));
  });

  it.each(['en', 'ru', 'kz'])('is said in %s', (lang) => {
    const text = new RegExp(`\\(N'common\\.notReadAgain', N'${lang}', N'([^']*)'`).exec(readSeedSql())?.[1];

    expect(text).toContain('{time}');
  });
});
