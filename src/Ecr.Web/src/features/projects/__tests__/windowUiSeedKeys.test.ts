import { readdirSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';
import { readSeedSql } from '@/test/seedSql';

/**
 * ✎ project-window (етап 2, клієнт): усе, що екрани вікна проєкту просять у `t()` під `projects.window.*`,
 * `projects.windowDefault.*`, `projects.owner.*` і `projects.rule.*`, є в секції `PROJECTS:window-ui` сіду трьома мовами
 * з однаковими підстановками; зайвих ключів у секції немає. Прибрані ключі календаря політик («Year grace» політики,
 * «свій річний запас» проєкту, примітка річної доріжки) код не просить, і вони лежать лише в `#UiRemoved`.
 */
const seed = readSeedSql();
const Marker = '-- PROJECTS:window-ui ── ';
const End = `${Marker}кінець секції ──`;

function sources(dir: string): string[] {
  return readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) return entry.name === '__tests__' ? [] : sources(full);
    return /\.tsx?$/.test(entry.name) ? [readFileSync(full, 'utf8')] : [];
  });
}

const files = [
  ...sources(path.resolve(process.cwd(), 'src', 'features', 'projects')),
  ...sources(path.resolve(process.cwd(), 'src', 'pages')),
];

const used = new Set<string>();
for (const text of files) {
  for (const match of text.matchAll(/'(projects\.(?:window|windowDefault|owner|rule)(?:\.[A-Za-z0-9]+)+)'/g)) {
    used.add(match[1] ?? '');
  }
}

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

describe('каталог екранів вікна проєкту', () => {
  const en = rows('en');
  const ru = rows('ru');
  const kz = rows('kz');

  it('код просить ключі, і вони всі є в en, ru і kz', () => {
    expect(used.size).toBeGreaterThan(80);
    expect([...used].filter((key) => !en.has(key) || !ru.has(key) || !kz.has(key))).toEqual([]);
  });

  it('у секції немає зайвих ключів, мови збігаються за складом і підстановками', () => {
    expect([...en.keys()].filter((key) => !used.has(key))).toEqual([]);
    expect([...ru.keys()].sort()).toEqual([...en.keys()].sort());
    expect([...kz.keys()].sort()).toEqual([...en.keys()].sort());
    const broken = [...en.entries()]
      .filter(([key, text]) => placeholders(ru.get(key) ?? '') !== placeholders(text) || placeholders(kz.get(key) ?? '') !== placeholders(text))
      .map(([key]) => key);
    expect(broken).toEqual([]);
  });

  it('прибрані ключі календаря політик не вживаються й не лишилися в каталозі', () => {
    for (const key of [
      'periods.policyCalendar.input.yearGrace',
      'periods.policyCalendar.input.yearGraceHint',
      'periods.policyCalendar.lane.ownYearGrace',
      'periods.policyCalendar.lane.yearNote',
    ]) {
      expect(files.some((text) => text.includes(`'${key}'`)), key).toBe(false);
      for (const lang of ['en', 'ru', 'kz']) {
        // Рівно один рядок — у `#UiRemoved`; вставки в каталог немає.
        expect(seed.split(`(N'${key}', N'${lang}'`).length - 1, `${key}/${lang}`).toBe(1);
      }
    }
  });
});
