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
  change('TITLE', 'Name', 'en: Old', 'en: New'),
  change('ROWS', 'RowMode', 'Fixed', 'Mixed'),
  change('ROWS2', 'RowMode', 'Dynamic', 'Fixed'),
  change('LAYOUT', 'LayoutKind', 'MonthsInColumns', 'MonthsInRows'),
  change('LAYOUT2', 'LayoutKind', 'Static', 'PerPeriodInstance'),
  change('MONTH', 'MonthPlacement', 'none', '3'),
  change('LOCK', 'IsReadOnly', 'editable', 'readOnly'),
  change('OPEN', 'IsReadOnly', 'readOnly', 'editable'),
  change('CODE', 'Code', 'OLD', 'NEW'),
  change('COUNT', 'CellFormulas', null, '4'),
  change('BOUND', 'Bindings', 'M1: OUT', null),
  change('BLANK', 'Name', '', 'en: New'),
  change('LINK', 'MonthLink', 'GAS', 'OIL'),
  // The server says these column by column.
  change('ROWDEF', 'RowDefaults', null, 'Flow: 1 → 2; Status: — → Stopped'),
  // A registry the reader may not see: words, not a code.
  change('DENIED', 'LookupRegistryDefId', '{noAccess}', 'Open list'),
  change('DENIEDROW', 'RowDefaults', null, 'State: {noAccess} → {noAccess}'),
  change('DENIEDCOL', 'DefaultValue', null, '{noAccess}'),
];

const expected: Record<string, Record<string, string>> = {
  en: {
    MUST: 'Required: Optional → Required', TYPE: 'Data type: Text → Number', SUM: 'Show total: no → yes', HIDE: 'Hidden: no → yes',
    CELL: 'Formula: Typed value → Formula', NAME: 'Header: required → formula', OTHER: 'NotKnownYet: optional → —',
    TITLE: 'Name: en: Old → en: New', ROWS: 'Rows: Fixed by the template → Fixed plus rows the person adds',
    ROWS2: 'Rows: Added by the person filling in the form → Fixed by the template', LAYOUT: 'Layout: Months in columns → Months in rows',
    LAYOUT2: 'Layout: Static (independent of period) → Separate instance per period', MONTH: 'Column month: Not tied to a month → March',
    LOCK: 'Read-only: no → yes', OPEN: 'Read-only: yes → no', CODE: 'Code: OLD → NEW', COUNT: 'Formulas: — → 4', BOUND: 'Bindings: M1: OUT → —',
    BLANK: 'Name: — → en: New', LINK: 'Linked to the name: GAS → OIL', ROWDEF: 'Default value: Flow: 1 → 2; Status: — → Stopped',
    DENIED: 'Registry: No access → Open list', DENIEDROW: 'Default value: State: No access → No access', DENIEDCOL: 'Default value: — → No access',
  },
  ru: {
    MUST: 'Обязательный: Необязательный → Обязательный', TYPE: 'Тип данных: Текст → Число', SUM: 'Показывать итог: нет → да',
    HIDE: 'Скрытый: нет → да', CELL: 'Формула: Ввод вручную → Формула', NAME: 'Заголовок: required → formula', OTHER: 'NotKnownYet: optional → —',
    TITLE: 'Название: en: Old → en: New', ROWS: 'Строки: Заданы шаблоном → Заданные шаблоном и добавленные вручную',
    ROWS2: 'Строки: Добавляет тот, кто заполняет форму → Заданы шаблоном', LAYOUT: 'Макет: Месяцы в столбцах → Месяцы в строках',
    LAYOUT2: 'Макет: Статичный (не зависит от периода) → Отдельный экземпляр на каждый период', MONTH: 'Месяц столбца: Не привязан к месяцу → Март',
    LOCK: 'Только чтение: нет → да', OPEN: 'Только чтение: да → нет', CODE: 'Код: OLD → NEW', COUNT: 'Формулы: — → 4', BOUND: 'Привязки: M1: OUT → —',
    BLANK: 'Название: — → en: New', LINK: 'Связан с именем: GAS → OIL', ROWDEF: 'Значение по умолчанию: Flow: 1 → 2; Status: — → Stopped',
    DENIED: 'Справочник: Нет доступа → Open list', DENIEDROW: 'Значение по умолчанию: State: Нет доступа → Нет доступа', DENIEDCOL: 'Значение по умолчанию: — → Нет доступа',
  },
  kz: {
    MUST: 'Міндетті: Міндетті емес → Міндетті', TYPE: 'Деректер түрі: Мәтін → Сан', SUM: 'Жиынын көрсету: жоқ → иә', HIDE: 'Жасырын: жоқ → иә', CELL: 'Формула: Қолмен енгізу → Формула', NAME: 'Тақырыбы: required → formula',
    OTHER: 'NotKnownYet: optional → —',
    TITLE: 'Атауы: en: Old → en: New', ROWS: 'Жолдар: Үлгіде белгіленген → Үлгіде белгіленген және адам қосатын жолдар',
    ROWS2: 'Жолдар: Форманы толтыратын адам қосады → Үлгіде белгіленген', LAYOUT: 'Орналасуы: Айлар бағандарда → Айлар жолдарда',
    LAYOUT2: 'Орналасуы: Статикалық (кезеңге тәуелсіз) → Әр кезеңге жеке дана', MONTH: 'Баған айы: Айға байланыстырылмаған → Наурыз',
    LOCK: 'Тек оқу: жоқ → иә', OPEN: 'Тек оқу: иә → жоқ', CODE: 'Код: OLD → NEW', COUNT: 'Формулалар: — → 4', BOUND: 'Байланыстырулар: M1: OUT → —',
    BLANK: 'Атауы: — → en: New', LINK: 'Байланысқан атауы: GAS → OIL', ROWDEF: 'Әдепкі мән: Flow: 1 → 2; Status: — → Stopped',
    DENIED: 'Анықтамалық: Қолжетімділік жоқ → Open list', DENIEDROW: 'Әдепкі мән: State: Қолжетімділік жоқ → Қолжетімділік жоқ', DENIEDCOL: 'Әдепкі мән: — → Қолжетімділік жоқ',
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
  const row = new RegExp(`\\(N'((?:documents|columns|enum|rows|campaign|mapping|version|common|sheets|tableDef|periods|methodologies)\\.[^']+)',\\s*N'${lang}',\\s*N'((?:[^']|'')*)'\\s*(?:,\\s*\\d+\\s*)?\\)`, 'g');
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
