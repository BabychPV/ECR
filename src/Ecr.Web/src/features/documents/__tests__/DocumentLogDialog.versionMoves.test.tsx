import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { language, loadCatalog, setLanguage } from '@/shared/i18n';
import { testTheme } from '@/test/render';
import { readSeedSql } from '@/test/seedSql';
import { DocumentLogDialog } from '../DocumentLogDialog';

/**
 * F191: "More → History" says that the document was moved to another version of the template, and which typed numbers the next load may
 * replace. The texts are those of the seed: what is read here is what a person reads.
 *
 * Mutations: do not draw the moves in the dialog — all red; draw the warning without its columns — red by the column.
 */
const Named = {
  at: '2099-10-03T10:00:00Z', byDisplayName: 'Olena Koval', fromVersion: '2.0.0', toVersion: '3.0.0', fromPeriodKey: 209909,
  typedColumns: ['S1.T1.C8', 'S1.T1.C9 → S1.T1.C10'], typedColumnsOmitted: false, wholeProject: false,
};
const Plain = {
  at: '2099-10-01T10:00:00Z', byDisplayName: 'Olena Koval', fromVersion: '1.0.0', toVersion: '2.0.0', fromPeriodKey: null,
  typedColumns: [], typedColumnsOmitted: false, wholeProject: true,
};

const urls: string[] = [];

/** The seed rows of these keys in one language. */
function seedCatalog(lang: string): Record<string, string> {
  const row = new RegExp(`\\(N'((?:workflow|state)\\.[^']+)',\\s*N'${lang}',\\s*N'((?:[^']|'')*)'`, 'g');
  return Object.fromEntries([...readSeedSql().matchAll(row)].map((m) => [m[1] ?? '', (m[2] ?? '').replaceAll("''", "'")]));
}

function respond(moves: unknown, catalog: Record<string, string> = {}, version = 'test'): void {
  urls.length = 0;
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input);
    urls.push(url);
    const body = url.includes('/version-moves') ? moves : url.includes('/workflow/history') ? [] : { version, strings: catalog };
    return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
  }));
}

function show(year = false): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <DocumentLogDialog kind="history" documentId={1} periodKey={209909} year={year} onClose={() => undefined} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('DocumentLogDialog: moves to another version of the template', () => {
  it.each(['en', 'ru', 'kz'])('says who moved it, from what to what, and which typed numbers are at risk (%s)', async (lang) => {
    const catalog = seedCatalog(lang);
    const before = language();
    respond({ moves: [Named, Plain], olderOmitted: true }, catalog, `test-${lang}`);
    await loadCatalog(lang, 'private');
    setLanguage(lang);
    try {
      show();
      const [named, plain] = await screen.findAllByTestId('document-version-move');
      for (const word of ['Olena Koval', '2.0.0', '3.0.0', 'S1.T1.C8', 'S1.T1.C9 → S1.T1.C10']) expect(named?.textContent).toContain(word);
      const warning = within(named as HTMLElement).getByTestId('document-version-move-typed');
      expect(warning.textContent).toContain(catalog['workflow.versionMoveTyped'] ?? 'no text in the seed');
      expect(plain?.textContent).toContain('1.0.0');
      expect(within(plain as HTMLElement).queryByTestId('document-version-move-typed')).toBeNull();
      expect(screen.getByTestId('document-version-moves').textContent).toContain(catalog['workflow.versionMovesOlder'] ?? 'no text in the seed');
      expect(screen.getByTestId('document-version-moves').textContent).not.toMatch(/workflow\.|[{}]/);
    } finally {
      vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ version: 'none', strings: {} }), {
        status: 200, headers: { 'Content-Type': 'application/json' },
      })));
      await loadCatalog(lang, 'private');
      setLanguage(before);
    }
  });

  it('a move without a named first month says the versions, and neither a month nor the whole project', async () => {
    respond({ moves: [{ ...Plain, wholeProject: false }, Plain], olderOmitted: false });
    show();
    const [plain, whole] = await screen.findAllByTestId('document-version-move');
    expect(plain?.textContent).toContain('workflow.versionMove');
    expect(plain?.textContent).not.toMatch(/versionMoveFrom|versionMoveWhole/);
    expect(whole?.textContent).toContain('workflow.versionMoveWhole');
  });

  it('names that did not fit are told, also when none of them is shown', async () => {
    respond({ moves: [{ ...Named, typedColumns: [], typedColumnsOmitted: true }], olderOmitted: false });
    show();
    const warning = await screen.findByTestId('document-version-move-typed');
    expect(warning.textContent).toContain('workflow.versionMoveTypedOmitted');
  });

  it('a document that was never moved shows no block, and a year document asks for its year', async () => {
    respond({ moves: [], olderOmitted: false });
    show(true);
    await screen.findByTestId('workflow-history-empty');
    expect(urls).toContain('/api/v1/documents/1/version-moves?periodKey=209909&year=true');
    expect(screen.queryByTestId('document-version-moves')).toBeNull();
  });
});
