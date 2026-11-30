import { describe, expect, it } from 'vitest';
import { readSeedSql } from '@/test/seedSql';

/**
 * ✎ land-doc-delete-closed-period AC-0 (UI-тест doc 100, 25.11): видалення документа з даними закритого періоду давало
 * `409 ECR-DOC-0409` із заголовком «The document is submitted» — заголовком коду, а не цього стану. Тепер стан має власний
 * заголовок: ключ `<messageKey>.title` (сервер бере його раніше за `err.<код>`, клієнт — так само).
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

describe('land-doc-delete-closed-period AC-0: заголовок відмови видалення', () => {
  it('закритий період має власний заголовок en/ru/kz, що не каже «подано»', () => {
    const key = 'err.ECR-DOC-0409.deleteClosedPeriod.title';
    expect(catalogValue(key, 'en')).toMatch(/closed period/i);
    expect(catalogValue(key, 'ru')).toMatch(/закрытого периода/);
    expect(catalogValue(key, 'kz')).toMatch(/жабық кезең/);
    for (const lang of ['en', 'ru', 'kz'] as const) {
      expect(catalogValue(key, lang)).not.toMatch(/submitted|подан|тапсырыл/i);
    }
  });
});