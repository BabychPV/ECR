import { describe, expect, it } from 'vitest';
import { readSeedSql } from '@/test/seedSql';

/**
 * F203: the PI tab with nothing to bind. A person who may change the template is told what to change in it; a person who may not is told
 * whom to ask. The text of the seed itself: a row with one text, not a pair of an old and a new one.
 */
function textOf(key: string, lang: string): string {
  const row = new RegExp(`\\(N'${key.replace(/\./gu, '\\.')}',\\s*N'${lang}',\\s*N'((?:[^']|'')*)'(?:,\\s*\\d+)?\\)`, 'u').exec(readSeedSql());
  expect(row, `${key} (${lang}) is not in the seed`).not.toBeNull();

  return (row?.[1] ?? '').toLowerCase();
}

const said = [
  { lang: 'en', draft: 'draft version of the template', ask: 'ask a template administrator' },
  { lang: 'ru', draft: 'черновике версии шаблона', ask: 'попросите администратора шаблона' },
  { lang: 'kz', draft: 'үлгі нұсқасының нобайында', ask: 'үлгі әкімшісінен' },
];

describe('F203: the PI tab with nothing to bind says what this person can do', () => {
  it.each(
    ['piBinding.noTemplateRowsFree', 'piBinding.noTemplateRowsYet', 'piBinding.noMonthColumns'].flatMap((key) =>
      said.map((words) => ({ key, ...words })),
    ),
  )('$key, $lang', ({ key, lang, draft, ask }) => {
    const own = textOf(key, lang);
    expect(own).toContain(draft);
    expect(own).not.toContain(ask);

    const other = textOf(`${key}Ask`, lang);
    expect(other).toContain(ask);
    expect(other).not.toContain(draft);
  });
});
