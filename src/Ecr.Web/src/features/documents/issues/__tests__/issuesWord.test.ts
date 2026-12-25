import { describe, expect, it } from 'vitest';
import { readSeedSql } from '@/test/seedSql';

/*
 * One word for the issues of a document in Kazakh: the tab is called "Ескертулер", but the button that opens it, the hints that name it
 * and the document list used another word, so the person looked for a tab that is not there.
 */
const rows = [...readSeedSql().matchAll(/\(N'((?:document|documents|inspector|calcStatus)\.[^']+)',\s*N'kz',\s*N'((?:[^']|'')*)'\)/g)];

describe('the issues of a document in Kazakh', () => {
  it('the tab, what opens it and what names it use one word', () => {
    const text = (key: string): string => rows.find((row) => row[1] === key)?.[2] ?? '';
    expect(text('inspector.tabIssues')).toBe('Ескертулер');
    expect(text('document.notices.showIssues')).toBe('Ескертулерді көрсету');
    expect(rows.filter((row) => /ескертпе/i.test(row[2] ?? '')).map((row) => row[1])).toEqual([]);
  });
});
