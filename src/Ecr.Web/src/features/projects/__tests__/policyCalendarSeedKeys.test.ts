import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';
import { readSeedSql } from '@/test/seedSql';

/**
 * ✎ policy-calendar (12.12): усе, що календар політики просить у `t()` під `periods.policyCalendar.*`, є в секції
 * `PROJECTS:policy-calendar` сіду трьома мовами з однаковими підстановками; зайвих ключів у секції немає; прибрані ключі
 * текстового прев'ю (`periods.policyPreview.title|newTitle|sample|sampleNew|period|year`) код більше не просить, і вони
 * лежать у `#UiRemoved`, а не в каталозі.
 */
const seed = readSeedSql();
const Marker = '-- PROJECTS:policy-calendar';
const End = `${Marker} ── кінець секції ──`;

const files = ['PeriodPolicyManager.tsx', 'PolicyCalendar.tsx', 'PolicyEditor.tsx'].map((name) =>
  readFileSync(path.resolve(process.cwd(), 'src', 'features', 'projects', name), 'utf8'),
);

const used = new Set<string>();
for (const text of files) {
  for (const match of text.matchAll(/'(periods\.policyCalendar(?:\.[A-Za-z0-9]+)+)'/g)) used.add(match[1] ?? '');
}

function rows(lang: 'en' | 'ru' | 'kz'): Map<string, string> {
  const marker = lang === 'en' ? `${Marker} ── en;` : `${Marker} ── ru/kz:`;
  const begin = seed.indexOf(marker);
  const end = seed.indexOf(End, begin);
  expect(begin, `секція ${lang} є`).toBeGreaterThan(0);
  expect(end).toBeGreaterThan(begin);

  const out = new Map<string, string>();
  const pattern = new RegExp(`\\(N'([^']+)', N'${lang}', N'((?:[^']|'')*)'`, 'g');
  for (const match of seed.slice(begin, end).matchAll(pattern)) out.set(match[1] ?? '', (match[2] ?? '').replace(/''/g, "'"));
  return out;
}

const placeholders = (text: string): string => [...text.matchAll(/\{(\w+)\}/g)].map((m) => m[1]).sort().join(',');

describe('каталог календаря політики', () => {
  const en = rows('en');
  const ru = rows('ru');
  const kz = rows('kz');

  it('код просить ключі, і вони всі є в en, ru і kz', () => {
    expect(used.size).toBeGreaterThan(40);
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

  it('прибрані ключі прев\'ю не вживаються й не лишилися в каталозі', () => {
    for (const name of ['title', 'newTitle', 'sample', 'sampleNew', 'period', 'year']) {
      const key = `periods.policyPreview.${name}`;
      expect(files.some((text) => text.includes(`'${key}'`)), key).toBe(false);
      for (const lang of ['en', 'ru', 'kz']) {
        // Рівно один рядок — у `#UiRemoved`; вставки в каталог немає.
        expect(seed.split(`(N'${key}', N'${lang}'`).length - 1, `${key}/${lang}`).toBe(1);
      }
    }
  });
});
