import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { language, loadCatalog, setLanguage } from '@/shared/i18n';
import { testTheme } from '@/test/render';
import { readSeedSql } from '@/test/seedSql';
import { VersionDiff } from '../VersionDiff';

/**
 * J01: "Was / Becomes" of the comparison of two versions is in the language of the reader, not in words of the code. The texts are those of the
 * seed.
 *
 * Mutations: show `change.oldValue` as it came - ru and kz red; translate the code of an added column too - red by the column named "required".
 */
const versions = [
  { id: 10, version: '1.0', status: 'Published', presentationRevision: 0, clonedFromVersionId: null, publishedAt: null },
  { id: 11, version: '2.0', status: 'Draft', presentationRevision: 0, clonedFromVersionId: 10, publishedAt: null },
] as const;

const changes = [
  { elementPath: 'S1.T1.MUST', kind: 'Modified', changeClass: 'Breaking', oldValue: 'optional', newValue: 'required' },
  { elementPath: 'S1.T1.FREE', kind: 'Modified', changeClass: 'Safe', oldValue: 'required', newValue: 'optional' },
  { elementPath: 'S1.T1.TYPE', kind: 'Modified', changeClass: 'Breaking', oldValue: 'Decimal', newValue: 'Bool' },
  { elementPath: 'S1.T1.SUM', kind: 'Presentation', changeClass: 'Presentation', oldValue: 'no total', newValue: 'total shown' },
  { elementPath: 'S1.T1.PLACE', kind: 'Presentation', changeClass: 'Presentation', oldValue: '3', newValue: '4' },
  // An added element has its own code there, whatever it is called.
  { elementPath: 'S1.T1.required', kind: 'Added', changeClass: 'Safe', oldValue: null, newValue: 'required' },
];

const expected: Record<string, Record<string, [string, string]>> = {
  en: {
    MUST: ['Optional', 'Required'], FREE: ['Required', 'Optional'], TYPE: ['Number', 'Yes / no'],
    SUM: ['No total', 'Show total'], PLACE: ['3', '4'], required: ['—', 'required'],
  },
  ru: {
    MUST: ['Необязательный', 'Обязательный'], FREE: ['Обязательный', 'Необязательный'], TYPE: ['Число', 'Да / нет'],
    SUM: ['Без итога', 'Показывать итог'], PLACE: ['3', '4'], required: ['—', 'required'],
  },
  kz: {
    MUST: ['Міндетті емес', 'Міндетті'], FREE: ['Міндетті', 'Міндетті емес'], TYPE: ['Сан', 'Иә / жоқ'],
    SUM: ['Жиынсыз', 'Жиынын көрсету'], PLACE: ['3', '4'], required: ['—', 'required'],
  },
};

/** The seed rows of these keys in one language. */
function seedCatalog(lang: string): Record<string, string> {
  const row = new RegExp(`\\(N'((?:version|columns|enum|import|common)\\.[^']+)',\\s*N'${lang}',\\s*N'((?:[^']|'')*)'\\s*(?:,\\s*\\d+\\s*)?\\)`, 'g');
  return Object.fromEntries([...readSeedSql().matchAll(row)].map((m) => [m[1] ?? '', (m[2] ?? '').replaceAll("''", "'")]));
}

function respond(version: string, strings: Record<string, string>, sent: readonly unknown[] = changes): void {
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const body = String(input).includes('/diff/')
      ? { changes: sent, affectedDocumentCount: 0, fromVersionId: 10, toVersionId: 11 }
      : { version, strings };
    return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
  }));
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('VersionDiff: what a property was and what it becomes', () => {
  it.each(['en', 'ru', 'kz'])('is said in the language of the reader (%s)', async (lang) => {
    const catalog = seedCatalog(lang);
    const before = language();
    respond(`diff-${lang}`, catalog);
    await loadCatalog(lang, 'private');
    setLanguage(lang);
    try {
      render(
        <MantineProvider theme={testTheme}>
          <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
            <VersionDiff templateVersionId={11} versions={versions} />
          </QueryClientProvider>
        </MantineProvider>,
      );
      fireEvent.click(screen.getByRole('button', { name: catalog['version.diff'] ?? 'no text in the seed' }));
      const dialog = await screen.findByRole('dialog');
      fireEvent.click(within(dialog).getByLabelText(catalog['version.diffOther'] ?? 'no text in the seed'));
      fireEvent.click(await screen.findByRole('option', { name: 'v1.0' }));

      const shown: Record<string, string[]> = {};
      for (const change of changes) {
        const row = (await within(dialog).findByTitle(change.elementPath)).closest('tr');
        const cells = [...(row?.querySelectorAll('td') ?? [])].map((cell) => cell.textContent ?? '');
        shown[change.elementPath.slice('S1.T1.'.length)] = cells.slice(-2);
      }

      expect(shown).toEqual(expected[lang]);
    } finally {
      respond('none', {});
      await loadCatalog(lang, 'private');
      setLanguage(before);
    }
  });

  it('gives each change of one column a line of its own', async () => {
    const errors = vi.spyOn(console, 'error').mockImplementation(() => undefined);
    // Type and required mark together, place and total together; a new column and a new row of one code.
    const together = [
      { elementPath: 'S1.T1.BOTH', kind: 'Modified', changeClass: 'Breaking', oldValue: 'Decimal', newValue: 'Bool' },
      { elementPath: 'S1.T1.BOTH', kind: 'Modified', changeClass: 'Guarded', oldValue: 'optional', newValue: 'required' },
      { elementPath: 'S1.T1.BOTH', kind: 'Presentation', changeClass: 'Presentation', oldValue: '3', newValue: '4' },
      { elementPath: 'S1.T1.BOTH', kind: 'Presentation', changeClass: 'Presentation', oldValue: 'no total', newValue: 'total shown' },
      { elementPath: 'S1.T1.NEW', kind: 'Added', changeClass: 'Safe', oldValue: null, newValue: 'NEW' },
      { elementPath: 'S1.T1.NEW', kind: 'Added', changeClass: 'Safe', oldValue: null, newValue: 'NEW' },
    ];
    respond('keys', {}, together);
    try {
      render(
        <MantineProvider theme={testTheme}>
          <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
            <VersionDiff templateVersionId={11} versions={versions} />
          </QueryClientProvider>
        </MantineProvider>,
      );
      fireEvent.click(screen.getByRole('button', { name: '⟦version.diff⟧' }));
      const dialog = await screen.findByRole('dialog');
      fireEvent.click(within(dialog).getByLabelText(/version\.diffOther⟧/));
      fireEvent.click(await screen.findByRole('option', { name: 'v1.0' }));

      expect(await within(dialog).findAllByTitle(/^S1\.T1\./)).toHaveLength(together.length);
      expect(errors.mock.calls.filter((call) => String(call[0]).includes('same key'))).toEqual([]);
    } finally {
      errors.mockRestore();
    }
  });
});
