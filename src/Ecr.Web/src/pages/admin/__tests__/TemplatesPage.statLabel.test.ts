import { describe, expect, it } from 'vitest';
import { matchesStat, publishedCount, type TemplateListRow } from '@/features/templates/templateListModel';
import { readSeedEnCatalog, readSeedSql } from '@/test/seedSql';

/**
 * AN-96: the `templates.stat.published` tile counts TEMPLATES with a published version (`publishedCount` =
 * the tile's filter predicate), while the label said «published versions» — the number and the word diverged.
 *
 * ⛔ Mutation proof: bring back «published versions» in MERGE (en) or the Russian «published versions» (ru) — it fails.
 *
 * ⚠ The label is read from the SEED itself (client tests show `⟦…⟧` keys, not texts) — the same technique as in
 * `sheet-fill-summary.label.test.ts`.
 */
const seed = readSeedSql();

function mergeText(lang: 'en' | 'ru'): string {
  // ✎ en — `#UiEn` portions (readSeedEnCatalog); ru — `#I18N` portions (after the shared «changed texts» of the prelude).
  const merge = lang === 'en' ? readSeedEnCatalog() : seed.slice(seed.indexOf('INSERT INTO #I18N'));
  const row = new RegExp(String.raw`\(N'templates\.stat\.published',\s*N'${lang}',\s*N'([^']*)'`).exec(merge);
  expect(row, `09-seed.sql: немає templates.stat.published (${lang}) після MERGE`).not.toBeNull();

  return row?.[1] ?? '';
}

function rowWith(current: object | null): TemplateListRow {
  return { template: {}, name: 'T', versions: [], current, draft: null, lastDeprecated: null, state: null } as never;
}

describe('плитка «published»: підпис відповідає тому, що рахується', () => {
  it('рахує шаблони, а не версії: два Published-шаблони = 2', () => {
    const rows = [rowWith({ id: 1 }), rowWith({ id: 2 }), rowWith(null)];

    expect(publishedCount(rows)).toBe(2);
    expect(rows.filter((row) => matchesStat(row, 'published'))).toHaveLength(2);
  });

  it('en: не «versions» як одиниця рахунку', () => {
    expect(mergeText('en')).toBe('with a published version');
  });

  it('ru: не «версий» як одиниця рахунку', () => {
    expect(mergeText('ru')).toBe('с опубликованной версией');
  });
});
