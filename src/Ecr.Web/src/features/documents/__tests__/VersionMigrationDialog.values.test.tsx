import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider } from '@tanstack/react-query';
import { createQueryClient } from '@/app/queryClient';
import { VersionMigrationDialog } from '@/features/documents/VersionMigrationDialog';
import { language, loadCatalog, setLanguage } from '@/shared/i18n';
import { testTheme } from '@/test/render';
import { readSeedSql } from '@/test/seedSql';

/**
 * J01: the preview of a move to another version says what a property was and what it becomes in the language of the reader, not in the names and
 * words of the code. The texts are those of the seed.
 *
 * Mutation: show `field`, `oldValue` and `newValue` as they came - every language red.
 */
const change = (code: string, field: string, oldValue: string | null, newValue: string | null): Record<string, unknown> => ({
  path: `S1.T1.${code}`, kind: 'Modified', changeClass: 'Guarded', values: 1, field, oldValue, newValue,
});

const items = [
  change('MUST', 'IsRequired', 'optional', 'required'),
  change('TYPE', 'DataType', 'String', 'Decimal'),
  change('SUM', 'ShowTotal', 'False', 'True'),
  change('HIDE', 'IsHidden', 'False', 'True'),
  change('CELL', 'CellFormula', 'input', 'formula'),
  // A text a person wrote stays as it is, whatever it says.
  change('NAME', 'HeaderL10n', 'required', 'formula'),
  change('OTHER', 'NotKnownYet', 'optional', null),
];

const expected: Record<string, Record<string, string>> = {
  en: {
    MUST: 'Required: Optional → Required', TYPE: 'Data type: Text → Number', SUM: 'Show total: no → yes', HIDE: 'Hidden: no → yes',
    CELL: 'Formula: Typed value → Formula', NAME: 'Header: required → formula', OTHER: 'NotKnownYet: optional → —',
  },
  ru: {
    MUST: 'Обязательный: Необязательный → Обязательный', TYPE: 'Тип данных: Текст → Число', SUM: 'Показывать итог: нет → да',
    HIDE: 'Скрытый: нет → да', CELL: 'Формула: Ввод вручную → Формула', NAME: 'Заголовок: required → formula', OTHER: 'NotKnownYet: optional → —',
  },
  kz: {
    MUST: 'Міндетті: Міндетті емес → Міндетті', TYPE: 'Деректер түрі: Мәтін → Сан', SUM: 'Жиынын көрсету: жоқ → иә', HIDE: 'Жасырын: жоқ → иә', CELL: 'Формула: Қолмен енгізу → Формула', NAME: 'Тақырыбы: required → formula',
    OTHER: 'NotKnownYet: optional → —',
  },
};

const report = {
  documentId: 42, projectId: 7, documentCount: 1, fromVersionId: 1, fromVersion: '1.0', toVersionId: 2, toVersion: '2.0', mode: 'Safe', dryRun: true,
  applied: false, canApply: true, refusals: [], lockedOverridesLost: null, lockedOverrideItems: null, transferredValues: 10, lostValues: 0,
  guardedValues: 0, lockedSheets: 0, lockedSheetItemsTruncated: false, lostFormulaOverrides: null, warnings: null, items, itemsTruncated: false,
  otherProjectsOnSourceVersion: 0, otherDocumentsOnSourceVersion: 0,
};

/** The seed rows of these keys in one language. */
function seedCatalog(lang: string): Record<string, string> {
  const row = new RegExp(`\\(N'((?:documents|columns|enum|rows|mapping|version|common)\\.[^']+)',\\s*N'${lang}',\\s*N'((?:[^']|'')*)'\\s*(?:,\\s*\\d+\\s*)?\\)`, 'g');
  return Object.fromEntries([...readSeedSql().matchAll(row)].map((m) => [m[1] ?? '', (m[2] ?? '').replaceAll("''", "'")]));
}

function respond(version: string, strings: Record<string, string>): void {
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    const body = url.includes('/ui-strings') || url.includes('/i18n')
      ? { version, strings }
      : url.includes('/api/v1/me')
        ? { denies: [], grants: {}, isSimulation: false, language: 'en', mustChangePassword: false, permissions: [], simulatedForUserId: null, userId: 9, userName: 't' }
        : url.includes('/migrate-version') && init?.method === 'POST'
          ? report
          : {
              version, strings, projectId: 7, currentVersionId: 1, currentVersion: '1.0',
              targets: [{ id: 2, version: '2.0', status: 'Published', presentationRevision: 0, clonedFromVersionId: 1, publishedAt: null }],
            };
    return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
  }));
}

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('VersionMigrationDialog: what a property was and what it becomes', () => {
  it.each(['en', 'ru', 'kz'])('is said in the language of the reader (%s)', async (lang) => {
    const catalog = seedCatalog(lang);
    const text = (key: string): string => catalog[key] ?? `no ${key} in the seed`;
    const before = language();
    respond(`migrate-${lang}`, catalog);
    await loadCatalog(lang, 'private');
    setLanguage(lang);
    try {
      render(
        <MantineProvider theme={testTheme}>
          <QueryClientProvider client={createQueryClient()}>
            <VersionMigrationDialog documentId={42} onClose={() => undefined} jobId={null} onJobChange={() => undefined} />
          </QueryClientProvider>
        </MantineProvider>,
      );
      const select = await screen.findByRole('textbox', { name: text('documents.migrateTarget') });
      await waitFor(() => expect((select as HTMLInputElement).disabled).toBe(false));
      fireEvent.click(select);
      fireEvent.click(await screen.findByRole('option', { name: '2.0' }));
      fireEvent.click(screen.getByTestId('migrate-dry-run'));

      const table = await screen.findByRole('table', { name: text('documents.migrateVersionTitle') });
      const shown = Object.fromEntries(
        within(table).getAllByRole('row').slice(1).map((row) => {
          const [path = '', ...rest] = (row.querySelector('td')?.textContent ?? '').split(' ');
          return [path.slice('S1.T1.'.length), rest.join(' ')];
        }),
      );
      expect(shown).toEqual(expected[lang]);
    } finally {
      respond('none', {});
      await loadCatalog(lang, 'private');
      setLanguage(before);
    }
  });
});
