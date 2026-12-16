import { describe, expect, it } from 'vitest';
import { readSeedSql } from '@/test/seedSql';

/**
 * ✎ restore-retry: секція `PROJECTS:restore-retry` сіду — позначка «повторна спроба N з 3» і лист «буде повтор» — трьома
 * мовами з однаковими підстановками; підстановки позначки — саме ті, що передає вкладка Lifecycle (`attempt`, `max`).
 */
const seed = readSeedSql();
const Marker = '-- PROJECTS:restore-retry ── ';
const End = `${Marker}кінець секції ──`;

function rows(lang: 'en' | 'ru' | 'kz'): Map<string, string> {
  const begin = seed.indexOf(Marker);
  const end = seed.indexOf(End, begin);
  expect(begin, 'секція є').toBeGreaterThan(0);
  expect(end).toBeGreaterThan(begin);

  const out = new Map<string, string>();
  const pattern = new RegExp(`\\(N'([^']+)', N'${lang}', N'((?:[^']|'')*)'`, 'g');
  for (const match of seed.slice(begin, end).matchAll(pattern)) out.set(match[1] ?? '', (match[2] ?? '').replace(/''/g, "'"));
  return out;
}

const placeholders = (text: string): string => [...text.matchAll(/\{(\w+)\}/g)].map((m) => m[1]).sort().join(',');

describe('каталог повтору нічного повернення з архіву', () => {
  const en = rows('en');
  const ru = rows('ru');
  const kz = rows('kz');

  it('позначка й лист є в en, ru і kz з однаковими підстановками', () => {
    expect([...en.keys()].sort()).toEqual([
      'notifications.archiveTransfer.restoreRetrying.body',
      'notifications.archiveTransfer.restoreRetrying.subject',
      'projects.unarchiveRetry.pending',
    ]);
    expect([...ru.keys()].sort()).toEqual([...en.keys()].sort());
    expect([...kz.keys()].sort()).toEqual([...en.keys()].sort());
    const broken = [...en.entries()]
      .filter(([key, text]) => placeholders(ru.get(key) ?? '') !== placeholders(text) || placeholders(kz.get(key) ?? '') !== placeholders(text))
      .map(([key]) => key);
    expect(broken).toEqual([]);
    expect(placeholders(en.get('projects.unarchiveRetry.pending') ?? '')).toBe('attempt,max');
  });
});
