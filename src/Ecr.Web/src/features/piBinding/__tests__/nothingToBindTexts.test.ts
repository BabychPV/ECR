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

  it.each([
    { lang: 'en', order: 'bind them here', orderOne: 'bind it here', ask: 'administrator' },
    { lang: 'ru', order: 'привяжите их здесь', orderOne: 'привяжите её здесь', ask: 'администратора' },
    { lang: 'kz', order: 'байланыстырыңыз', orderOne: 'байланыстырыңыз', ask: 'әкімшіден' },
  ])('D05: the text does not order a person to bind who may have no right to; another line says whom to ask ($lang)', ({ lang, order, orderOne, ask }) => {
    expect(textOf('piBinding.noTemplateRowsFree', lang)).not.toContain(order);
    expect(textOf('piBinding.noTemplateRowsYet', lang)).not.toContain(orderOne);
    expect(textOf('piBinding.askWhoBinds', lang)).toContain(ask);
  });
});
