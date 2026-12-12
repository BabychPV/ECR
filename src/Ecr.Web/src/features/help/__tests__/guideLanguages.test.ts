import { describe, expect, it } from 'vitest';
import { helpSectionIds, loadHelpSections } from '../guideContent';
import { documentTitle, parseMarkdown } from '../markdown';

/**
 * ru і kz довідки — справжній переклад, а не копія англійської (b60: «/help/ru/index показує
 * англійський індекс»). Тест падає, якщо розділ ru/kz відсутній, порожній, збігається з en
 * або має англійський заголовок (тобто довідка мовчки «впала» б на en).
 */
describe('Довідка: ru і kz не падають на англійську', () => {
  for (const lang of ['ru', 'kz'] as const) {
    it(`${lang}: той самий набір розділів, що в en`, () => {
      expect(helpSectionIds(lang)).toEqual(helpSectionIds('en'));
      expect(helpSectionIds(lang)).toContain('index');
    });

    it(`${lang}: кожен розділ перекладено — текст і заголовок відрізняються від en, кирилиця є`, async () => {
      const en = new Map((await loadHelpSections('en')).map((section) => [section.id, section.source]));
      const sections = await loadHelpSections(lang);
      expect(sections.length).toBeGreaterThan(20);
      for (const section of sections) {
        const english = en.get(section.id);
        expect(section.source.length, `${lang}/${section.id}: порожній`).toBeGreaterThan(200);
        expect(section.source, `${lang}/${section.id}: збігається з en`).not.toBe(english);
        const title = documentTitle(parseMarkdown(section.source)) ?? '';
        const englishTitle = documentTitle(parseMarkdown(english ?? '')) ?? '';
        expect(title, `${lang}/${section.id}: заголовок як в en`).not.toBe(englishTitle);
        expect(title, `${lang}/${section.id}: заголовок без кирилиці`).toMatch(/\p{Script=Cyrillic}/u);
      }
    });

    it(`${lang}: у довідці немає прибраної сторінки Expressions`, async () => {
      for (const section of await loadHelpSections(lang)) {
        expect(section.source, `${lang}/${section.id}`).not.toMatch(/Expressions/u);
      }
    });
  }
});
