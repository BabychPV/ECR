import { MantineProvider } from '@mantine/core';
import { cleanup, render } from '@testing-library/react';
import { afterEach, describe, expect, it } from 'vitest';
import { readSeedSql } from '@/test/seedSql';
import { DocumentIssues } from '../DocumentListMarks';

/*
 * F85: the list said "49+" and the document 49. The plus meant "there may be more": the saved check is older than the source document or
 * the results. Now the row says it in words, and the hint says why and what to do. A source changed after the approval is another case:
 * the document does show more, and a new check does not change the number.
 */
const base = { errorCount: 24, warningCount: 25, modifiedAt: '2026-01-20T09:00:00Z', resultsStaleUndetermined: null };

afterEach(cleanup);

/** What a person reads: without the style sheet that the provider puts beside it. */
function textOf(container: HTMLElement): string {
  const copy = container.cloneNode(true) as HTMLElement;
  copy.querySelectorAll('style').forEach((sheet) => sheet.remove());
  return copy.textContent ?? '';
}

function show(document: Parameters<typeof DocumentIssues>[0]['document']): { number: string; words: string | null; hint: string; all: string } {
  const { container } = render(
    <MantineProvider>
      <DocumentIssues document={document} />
    </MantineProvider>,
  );
  const id = container.querySelector('[aria-describedby]')?.getAttribute('aria-describedby') ?? '';
  return {
    number: container.querySelector('[data-issue-count]')?.textContent ?? '',
    words: container.querySelector('[data-issues-inexact]')?.textContent ?? null,
    hint: globalThis.document.getElementById(id)?.textContent ?? '',
    all: textOf(container),
  };
}

describe('F85: a number of issues that is not exact', () => {
  it('an exact number stands alone', () => {
    const shown = show({ ...base, issuesAtLeast: false });
    expect(shown.number).toBe('49');
    expect(shown.words).toBeNull();
    expect(shown.hint).toBe('⟦documents.issuesHint (errors=24, warnings=25)⟧');
  });

  it('checked before the source or the results changed: words, no plus, the reason in the hint', () => {
    const shown = show({ ...base, issuesAtLeast: true });
    expect(shown.number).toBe('49');
    expect(shown.words).toBe('⟦documents.issuesNeedCheck⟧');
    expect(shown.hint).toContain('documents.issuesWithoutSource');
    expect(shown.all).not.toContain('+');
  });

  it('the source changed after the approval: the document shows more, the hint names the months', () => {
    const shown = show({ ...base, issuesAtLeast: true, sourceChangedPeriods: [202601, 202603] });
    expect(shown.number).toBe('49');
    expect(shown.words).toBe('⟦documents.issuesMoreInDocument⟧');
    expect(shown.hint).toMatch(/documents\.issuesMoreInDocumentHint \(months=.*2026.*2026\)/);
    expect(shown.hint).not.toContain('documents.issuesWithoutSource');
  });
});

describe('F385: the mark says what it counts', () => {
  const card = (document: Parameters<typeof DocumentIssues>[0]['document']): string =>
    textOf(
      render(
        <MantineProvider>
          <DocumentIssues document={document} card />
        </MantineProvider>,
      ).container,
    );

  it('a number with words beside it is named: "2 more in the document" read as two more', () => {
    expect(show({ ...base, issuesAtLeast: true, sourceChangedPeriods: [202601] }).all).toMatch(/^⟦documents\.issuesLabel⟧49·⟦documents\.issuesMoreInDocument⟧/);
    expect(show({ ...base, issuesAtLeast: true }).all).toMatch(/^⟦documents\.issuesLabel⟧49·⟦documents\.issuesNeedCheck⟧/);
  });

  it('a card has no heading above the number, so it is always named', () => {
    expect(card({ ...base, issuesAtLeast: false })).toMatch(/^⟦documents\.issuesLabel⟧49/);
  });

  it('a card says why there is no number, not a lone dash', () => {
    const unknown = { ...base, errorCount: null, warningCount: null };
    expect(card({ ...unknown, resultsStaleUndetermined: 'PartiallyHidden' })).toMatch(/^⟦documents\.board\.issuesHidden⟧/);
    cleanup();
    expect(card(unknown)).toMatch(/^⟦documents\.board\.issuesNotChecked⟧/);
  });

  it('a card of a checked document without issues has no mark', () => {
    expect(card({ ...base, errorCount: 0, warningCount: 0, issuesAtLeast: false })).toBe('');
  });
});

describe('F85: the texts', () => {
  const rows = [...readSeedSql().matchAll(/\(N'(documents\.[A-Za-z.]+)',\s*N'(en|ru|kz)',\s*N'((?:[^']|'')*)'(?:,\s*[01])?\)/g)];
  const text = (key: string, lang: string): string | undefined => rows.find((row) => row[1] === key && row[2] === lang)?.[3];

  it.each(['en', 'ru', 'kz'])('%s: every text is there, and the hint names the button that checks again', (lang) => {
    for (const key of ['issuesNeedCheck', 'issuesMoreInDocument', 'summaryWithIssuesHint', 'issuesLabel', 'board.issuesHidden', 'board.issuesNotChecked']) {
      expect(text(`documents.${key}`, lang), key).toBeTruthy();
    }
    expect(text('documents.issuesMoreInDocumentHint', lang)).toContain('{months}');
    const button = { en: '«Validate»', ru: '«Проверить»', kz: '«Тексеру»' }[lang] as string;
    expect(text('documents.issuesWithoutSource', lang)).toContain(button);
    // F107: the server marks the number also when a month has results and was never checked, so the hint can't claim a last check.
    const neverChecked = { en: 'has not been checked yet', ru: 'ещё не проверялся', kz: 'әлі тексерілмеген' }[lang] as string;
    expect(text('documents.issuesWithoutSource', lang)).toContain(neverChecked);
  });
});
