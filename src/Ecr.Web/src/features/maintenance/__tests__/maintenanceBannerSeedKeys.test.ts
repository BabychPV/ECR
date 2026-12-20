import { readdirSync, readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';
import { readSeedSql } from '@/test/seedSql';

/**
 * ✎ project-window (stage 7, portion 2, P7b): everything the maintenance window banner requests in `t()` under `maintenance.window.*` is in the section
 * `PROJECTS:archive-banner` of the seed in three languages with identical substitutions; there are no extra keys in the section.
 */
const seed = readSeedSql();
const Marker = '-- PROJECTS:archive-banner ── ';
const End = `${Marker}кінець секції ──`;

function sources(dir: string): string[] {
  return readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
    const full = path.join(dir, entry.name);
    if (entry.isDirectory()) return entry.name === '__tests__' ? [] : sources(full);
    return /\.tsx?$/.test(entry.name) ? [readFileSync(full, 'utf8')] : [];
  });
}

const files = [
  ...sources(path.resolve(process.cwd(), 'src', 'features', 'maintenance')),
  ...sources(path.resolve(process.cwd(), 'src', 'app')),
];

const used = new Set<string>();
for (const text of files) {
  for (const match of text.matchAll(/'(maintenance\.window(?:\.[A-Za-z0-9]+)+)'/g)) used.add(match[1] ?? '');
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

describe('каталог банера вікна обслуговування', () => {
  const en = rows('en');
  const ru = rows('ru');
  const kz = rows('kz');

  it('код просить ключі, і вони всі є в en, ru і kz', () => {
    expect(used.size).toBe(4);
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
});
