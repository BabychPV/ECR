import { readFileSync } from 'node:fs';
import path from 'node:path';
import { describe, expect, it } from 'vitest';
import { readSeedEnCatalog, readSeedSql } from '@/test/seedSql';

/**
 * ✎ Пакет A «екран документа: свіжість і навігація»: кожен НОВИЙ ключ є в сіді трьома мовами з однаковими підстановками
 * (`seed/features/DOCUX-docscreen-fresh.sql`) і справді вживається в коді. Ключ без рядка — `⟦key⟧` на екрані.
 */
const root = process.cwd();
const Keys: readonly (readonly [string, string])[] = [
  ['inspector.issues.calcPending', 'src/features/documents/issues/IssuesPanel.tsx'],
  ['inspector.issues.calcStale', 'src/features/documents/issues/IssuesPanel.tsx'],
  ['grid.noRowsYet', 'src/features/grid/DocumentGrid.tsx'],
  ['inspector.resize', 'src/features/documents/inspector/InspectorResizeHandle.tsx'],
  ['grid.toolbar.view', 'src/features/grid/DocumentGrid.tsx'],
  ['grid.toolbar.more', 'src/features/grid/DocumentGrid.tsx'],
  ['calculationIssues.badgeLabel', 'src/features/grid/TableNavigator.tsx'],
];

const seed = `${readSeedEnCatalog()}\n${readSeedSql()}`;
function text(key: string, lang: 'en' | 'ru' | 'kz'): string | null {
  const escaped = key.replace(/\./g, '\\.');
  const found = new RegExp(`\\(N'${escaped}', N'${lang}', N'((?:[^']|'')*)'`).exec(seed);
  return found?.[1] ?? null;
}
const placeholders = (value: string): string => [...value.matchAll(/\{(\w+)\}/g)].map((m) => m[1]).sort().join(',');

describe('пакет A: тексти в сіді', () => {
  it.each(Keys)('%s — вживається, en/ru/kz, ті самі підстановки, en без кирилиці', (key, file) => {
    expect(readFileSync(path.resolve(root, file), 'utf8')).toContain(`'${key}'`);
    const en = text(key, 'en');
    const ru = text(key, 'ru');
    const kz = text(key, 'kz');
    expect(en, `${key} en`).not.toBeNull();
    expect(ru, `${key} ru`).not.toBeNull();
    expect(kz, `${key} kz`).not.toBeNull();
    expect(placeholders(ru ?? '')).toBe(placeholders(en ?? ''));
    expect(placeholders(kz ?? '')).toBe(placeholders(en ?? ''));
    expect(en).not.toMatch(/[Ѐ-ӿ]/);
  });
});
