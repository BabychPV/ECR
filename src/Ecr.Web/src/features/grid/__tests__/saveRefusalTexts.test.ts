import { describe, expect, it } from 'vitest';
import { readSeedEnCatalog } from '@/test/seedSql';

/**
 * `U-17`, second half: the TEXTS themselves in the catalog.
 *
 * ⛔ Why separately from `DocumentGrid.saveRefusalOnce.test.tsx`. That one proves
 * that the two places are drawn with DIFFERENT keys — and it would stay green if both
 * keys carried the same sentence "Not saved — see the error above": on screen it
 * would again be the same refusal twice, with the same "above" pointing at what
 * is actually below. Keys are not text; text is checked against `09-seed.sql`.
 *
 * ⚠ Only the `MERGE` block is read — the same as in `a11yFixtures.tsx`: the
 * "changed texts" and "removed keys" sections above it carry OLD values, and it is
 * the old value that is being looked for here as an error.
 */
function mergeBlock(): string {
  // ✎ en catalog — the `#UiEn` portions of the seed/features files (readSeedEnCatalog).
  return readSeedEnCatalog();
}

function value(key: string): string {
  const escaped = key.replace(/\./gu, '\\.');
  const row = new RegExp(`\\(N'${escaped}',\\s*N'en',\\s*N'([^']*)'`, 'u').exec(mergeBlock());

  expect(row, `09-seed.sql: у MERGE немає ключа ${key} (en)`).not.toBeNull();

  return row?.[1] ?? '';
}

describe('U-17 · тексти відмови збереження', () => {
  it('позначка й заголовок банера — два різні тексти', () => {
    const mark = value('grid.saveFailedMark');
    const banner = value('grid.saveError');

    expect(mark).not.toBe('');
    expect(banner).not.toBe('');

    // ⛔ Exactly that defect: one sentence printed twice side by side.
    expect(mark.toLowerCase()).not.toBe(banner.toLowerCase());
  });

  it('жоден із них не відсилає «вище» — причина стоїть НИЖЧЕ позначки', () => {
    // ⛔ "see the error above" in the button row pointed to a banner that is
    // actually below it. A direction named wrongly is worse than
    // one not named: the person looks for the reason where it is not.
    for (const key of ['grid.saveFailedMark', 'grid.saveError']) {
      expect(value(key).toLowerCase(), key).not.toContain('above');
    }
  });
});
