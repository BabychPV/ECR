import { describe, expect, it } from 'vitest';
import { readSeedSql } from '@/test/seedSql';

/**
 * ✎ fx-doc-workflow-ux AC-4 (A-11): чернетку, яку колись повертали, сервер не видаляє («лише чернетки без історії
 * погодження», `DraftDocumentDeletion`), а відмова казала «The document is submitted» — заголовком коду `ECR-DOC-0409`.
 * Тепер стан має власний заголовок `<messageKey>.title` (як `deleteClosedPeriod`): правда про причину, без слова «подано».
 */
const seed = readSeedSql();

function catalogValue(key: string, lang: 'en' | 'ru' | 'kz'): string | undefined {
  const escaped = key.replace(/\./g, '\\.');
  const pattern =
    lang === 'en'
      ? new RegExp(`\\(N'${escaped}', N'en', N'((?:[^']|'')*)', [01]\\)`, 'g')
      : new RegExp(`\\(N'${escaped}', N'${lang}', N'((?:[^']|'')*)'\\)`, 'g');
  let value: string | undefined;
  for (const match of seed.matchAll(pattern)) value = (match[1] as string).replace(/''/g, "'");

  return value;
}

describe('fx-doc-workflow-ux AC-4: відмова видалення документа з історією погодження', () => {
  it('має власний заголовок en/ru/kz, що не каже «подано»', () => {
    const key = 'err.ECR-DOC-0409.deleteHasHistory.title';
    expect(catalogValue(key, 'en')).toMatch(/approval/i);
    expect(catalogValue(key, 'ru')).toMatch(/согласование/);
    expect(catalogValue(key, 'kz')).toMatch(/келісуден/);
    for (const lang of ['en', 'ru', 'kz'] as const) {
      expect(catalogValue(key, lang)).not.toMatch(/submitted|подан|тапсырыл/i);
    }
  });
});
