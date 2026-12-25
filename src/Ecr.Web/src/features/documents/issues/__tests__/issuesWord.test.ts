import { describe, expect, it } from 'vitest';
import { readSeedSql } from '@/test/seedSql';

/*
 * One word for the issues of a document in Kazakh: the tab is called "Ескертулер", but the button that opens it, the hints that name it
 * and the document list used another word, so the person looked for a tab that is not there.
 */

/** Texts that are shown. A row of #UiRemoved is no text: it names the old one, by which an existing database finds the key to delete. */
function shownRows(seed: string): RegExpMatchArray[] {
  const shown = seed.replace(/INSERT INTO #UiRemoved[\s\S]*?(?:OPTION \(RECOMPILE\);|\nGO\b)/g, '');
  return [...shown.matchAll(/\(N'((?:(?:document|documents|inspector|calcStatus)\.[^']+)|grid\.tree\.issues)',\s*N'kz',\s*N'((?:[^']|'')*)'\)/g)];
}

const withOldWord = (rows: RegExpMatchArray[]): (string | undefined)[] => rows.filter((row) => /ескертпе/i.test(row[2] ?? '')).map((row) => row[1]);

describe('the issues of a document in Kazakh', () => {
  it('the tab, what opens it and what names it use one word', () => {
    const rows = shownRows(readSeedSql());
    const text = (key: string): string => rows.find((row) => row[1] === key)?.[2] ?? '';
    expect(text('inspector.tabIssues')).toBe('Ескертулер');
    expect(text('document.notices.showIssues')).toBe('Ескертулерді көрсету');
    expect(withOldWord(rows)).toEqual([]);
  });

  it('a shown text with the other word is found, before and after the rows of removed keys', () => {
    const shown = (key: string): string => `INSERT INTO #I18N ([Key], Lang, Val)\nSELECT * FROM (VALUES\n    (N'${key}', N'kz', N'Ескертпелер')\n) AS v\nOPTION (RECOMPILE);\nGO\n`;
    const removed = shown('document.removed').replace('#I18N ([Key], Lang, Val)', '#UiRemoved ([Key], Lang, OldVal)');
    // Some blocks end without the option, at GO.
    for (const block of [removed, removed.replace('OPTION (RECOMPILE);', ';')]) {
      expect(withOldWord(shownRows(shown('document.before') + block + shown('document.after')))).toEqual(['document.before', 'document.after']);
    }
  });
});
