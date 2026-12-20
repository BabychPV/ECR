import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { act, fireEvent, screen, waitFor } from '@testing-library/react';
import { UiStringsCsvPanel } from '@/features/localization/UiStringsCsvPanel';
import { loadCatalog, resetMissingReports } from '@/shared/i18n';
import { renderWithQuery } from '@/test/render';

/**
 * Interface translation exchange via CSV (`BE-13` part 2), client side.
 *
 * ⛔ What exactly is proven here — and how each claim breaks:
 *   • choosing a file sends `dryRun=true` and NOTHING more. Remove the review —
 *     the first test fails;
 *   • «Apply» sends THE SAME `File` object with `dryRun=false`. Build
 *     a new `File` instead of the stored one — the second fails;
 *   • «Apply» is unavailable with a non-empty `errors`. Remove the condition —
 *     the third fails;
 *   • the refusal reason is shown as CATALOGUE text. Output `messageKey` as is —
 *     the third one fails again;
 *   • without the `System.ManageLocalization` right there is no panel. Remove the check —
 *     the fourth fails.
 *
 * ⚠ The catalogue is RAISED here (`loadCatalog`), not substituted: otherwise
 * `t()` returns the marked key, and the «text, not key» check would check
 * itself. That these strings are in `09-seed.sql` is guarded by
 * `EndpointCoverageTests.Кожен_рядок_якого_просить_клієнт_є_в_каталозі`, and
 * that is exactly why `rowErrorText` lists them as literals.
 */

const SlowEnvTimeout = 400_000;

/**
 * Catalogue strings needed by exactly this screen.
 *
 * ⚠ The five `uiStrings.exportCsv`/`uiStrings.import*` in `09-seed.sql` will appear in the
 * NEXT commit — the seed is added by the integrator. Until then
 * `EndpointCoverageTests.Кожен_рядок_якого_просить_клієнт_є_в_каталозі` and the
 * `a11y` gate are red, and this is an expected state, not something this suite should mask.
 * Here the strings are substituted, because the suite checks something ELSE: that a label is taken from the
 * CATALOGUE, not from the code. The question «is this string in the seed» is the guard's job, and
 * answering it from here would make it falsely green.
 */
const Strings: Record<string, string> = {
  'uiStrings.key': 'Key',
  'uiStrings.saved': 'Saved; the catalogue is now at revision {revision}.',
  'uiStrings.exportCsvLang': 'Export CSV ({language})',
  'uiStrings.importCsvLang': 'Import CSV… ({language})',
  'uiStrings.csvChooseLanguage': 'Choose a translation language to export or import CSV',
  'uiStrings.importLanguage': 'The file will be written to language: {language}',
  'uiStrings.importCounts': 'added {added}, updated {updated}, unchanged {unchanged}',
  'uiStrings.importBlockedHint':
    'Nothing has been written: fix the rows listed below and pick the file again.',
  'uiStrings.importReady': 'The file is valid: nothing to fix.',
  'import.title': 'Review the import',
  'import.row': 'Row',
  'import.reason': 'Reason',
  'import.apply': 'Apply',
  'import.rejected': '{count} rejected',
  'import.blockedTitle': 'This file cannot be applied as it is',
  'common.cancel': 'Cancel',
  'err.ECR-REQ-0422': 'Invalid request parameter',
  'err.ECR-REQ-0422.uiStringUnknownKey': 'This key does not exist in the default language.',
  'err.ECR-REQ-0422.uiStringEmptyValue': 'The translation is empty.',
  'err.ECR-REQ-0422.uiStringTooLong': 'The translation is longer than 1000 characters.',
  'err.ECR-REQ-0422.uiStringDuplicateKey': 'This key already appears earlier in the file.',
  'err.ECR-REQ-0422.placeholderMismatch':
    'The placeholders of "{key}" differ from the default language: expected [{expected}], got [{actual}].',
};

/** Registry languages: the reference and two translation languages — as in the seed. */
const Languages = [
  { code: 'en', nameNative: 'English', isDefault: true },
  { code: 'ru', nameNative: 'Русский', isDefault: false },
  { code: 'kz', nameNative: 'Қазақша', isDefault: false },
];

interface ImportCall {
  readonly url: string;
  readonly fileName: string;
}

let permissions: string[] = [];
let imports: ImportCall[] = [];
let report: unknown = null;
let exportUrls: string[] = [];
let fetchMock: ReturnType<typeof vi.fn>;
const downloads: string[] = [];

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'Content-Type': 'application/json' },
  });
}

function reportOf(overrides: Record<string, unknown> = {}): unknown {
  return {
    added: 2,
    updated: 1,
    unchanged: 5,
    errors: [],
    applied: false,
    revision: 7,
    ...overrides,
  };
}

beforeEach(() => {
  permissions = ['System.ManageLocalization'];
  imports = [];
  exportUrls = [];
  downloads.length = 0;
  report = reportOf();

  fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);

    if (/\/api\/v1\/me(\?|$)/.test(url)) {
      return json({ userId: 1, userName: 'a', language: 'en', permissions });
    }

    if (url.includes('/api/v1/languages')) return json(Languages);

    if (url.includes('/api/v1/ui-strings/import')) {
      const body = init?.body as FormData;
      const sent = body.get('file');

      imports.push({ url, fileName: sent instanceof File ? sent.name : String(sent) });

      return json(report);
    }

    if (url.includes('/api/v1/ui-strings/export.csv')) {
      exportUrls.push(url);

      return new Response('key,scope,en,ru,updatedAt\r\n', {
        status: 200,
        headers: {
          'Content-Type': 'text/csv',
          'Content-Disposition': 'attachment; filename=ui-strings-ru.csv',
        },
      });
    }

    if (url.includes('/api/v1/ui-strings/')) {
      return json({ languageCode: 'en', revision: 1, strings: Strings });
    }

    throw new Error(`неочікуваний запит у тесті: ${url}`);
  });

  vi.stubGlobal('fetch', fetchMock);

  let counter = 0;
  URL.createObjectURL = vi.fn(() => `blob:test/${String(++counter)}`);
  URL.revokeObjectURL = vi.fn();
  vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (
    this: HTMLAnchorElement,
  ) {
    downloads.push(this.download);
  });
});

afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
  resetMissingReports();
  localStorage.clear();
});

/** Raises the catalogue and draws the panel. */
async function show(language = 'ru'): Promise<void> {
  await act(async () => {
    await loadCatalog('en', 'private');
  });

  renderWithQuery(<UiStringsCsvPanel language={language} />);
}

/** Puts a file into the hidden `input[type=file]` and announces the selection. */
function pick(name: string): void {
  const file = new File(['key,ru\r\na.key,Альфа\r\n'], name, { type: 'text/csv' });
  const input = document.querySelector<HTMLInputElement>('input[type="file"]');

  if (input === null) throw new Error('прихованого input[type=file] немає в DOM');

  // ⚠ `files` in jsdom has only a getter, so the value is set by a descriptor:
  // `fireEvent.change(input, { target: { files } })` silently does nothing.
  Object.defineProperty(input, 'files', { value: [file], configurable: true });
  fireEvent.change(input);
}

async function importButton(): Promise<HTMLButtonElement> {
  return (await screen.findByRole(
    'button',
    { name: /Import CSV/ },
    { timeout: SlowEnvTimeout },
  )) as HTMLButtonElement;
}

async function applyButton(): Promise<HTMLButtonElement> {
  return (await screen.findByRole(
    'button',
    { name: 'Apply' },
    { timeout: SlowEnvTimeout },
  )) as HTMLButtonElement;
}

describe('UiStringsCsvPanel: обмін перекладом через CSV', () => {
  it(
    'вибір файлу надсилає ЛИШЕ перевірку — dryRun=true, жодного запису',
    async () => {
      await show();
      await importButton();

      pick('ui-strings-ru.csv');

      await screen.findByTestId('ui-strings-import-report', {}, { timeout: SlowEnvTimeout });

      // ⛔ Mutation proof: put `dryRun: false` in the call (or a flag from
      // state that is still `false` at the first step) — both assertions below
      // fail at once.
      expect(imports).toHaveLength(1);
      expect(imports[0]?.url).toContain('dryRun=true');
      expect(imports.some((call) => call.url.includes('dryRun=false'))).toBe(false);
      expect(imports[0]?.url).toContain('lang=ru');
    },
    SlowEnvTimeout,
  );

  it(
    'без помилок — «Застосувати» доступне і шле ТОЙ САМИЙ файл із dryRun=false',
    async () => {
      await show();
      await importButton();

      pick('translation.csv');

      const apply = await applyButton();

      // Mirror to the next test: an empty `errors` — the button is alive, and the
      // screen says there is nothing to fix.
      expect(apply.disabled).toBe(false);
      expect(screen.getByText(/nothing to fix/i)).toBeTruthy();
      expect(screen.queryByText('This file cannot be applied as it is')).toBeNull();

      fireEvent.click(apply);

      await waitFor(() => expect(imports).toHaveLength(2), { timeout: SlowEnvTimeout });

      // ⛔ Mutation proof: build a new `File` instead of the stored one — the name
      // will differ; leave `dryRun=true` the second time — there will be no write at all.
      expect(imports[1]?.url).toContain('dryRun=false');
      expect(imports[1]?.fileName).toBe('translation.csv');
      expect(imports[0]?.fileName).toBe('translation.csv');

      // The report closes only after a successful write.
      await waitFor(() => expect(screen.queryByTestId('ui-strings-import-report')).toBeNull(), {
        timeout: SlowEnvTimeout,
      });
    },
    SlowEnvTimeout,
  );

  it(
    'є помилки стрічок — «Застосувати» недоступне, причини показані текстом каталогу',
    async () => {
      report = reportOf({
        added: 0,
        updated: 0,
        errors: [
          { row: 2, key: 'no.such.key', messageKey: 'err.ECR-REQ-0422.uiStringUnknownKey' },
          { row: 5, key: 'a.key', messageKey: 'err.ECR-REQ-0422.uiStringDuplicateKey' },
          {
            row: 7,
            key: 'a.window',
            messageKey: 'err.ECR-REQ-0422.placeholderMismatch',
            params: { key: 'a.window', expected: 'from, to', actual: 'from' },
          },
        ],
      });

      await show();
      await importButton();

      pick('broken.csv');

      const apply = await applyButton();

      // ⛔ Mutation proof no. 1: remove `!isApplicable(report)` from `disabled` —
      // the button becomes alive with two rejected rows, and the client promises
      // a partial apply that the server never does.
      expect(apply.disabled).toBe(true);

      // ⛔ Mutation proof no. 2: show `failure.messageKey` instead of
      // `rowErrorText(...)` — both sentences disappear, and what stays on screen is
      // `err.ECR-REQ-0422.uiStringUnknownKey`.
      expect(screen.getByText('This key does not exist in the default language.')).toBeTruthy();
      expect(screen.getByText('This key already appears earlier in the file.')).toBeTruthy();
      expect(screen.queryByText('err.ECR-REQ-0422.uiStringUnknownKey')).toBeNull();
      expect(screen.queryByText('err.ECR-REQ-0422.uiStringDuplicateKey')).toBeNull();

      // ⛔ Class D1, mutation proof: do not pass `failure.params` to `rowErrorText` — what stays is
      // «[{expected}]» and «[{actual}]» in curly braces.
      expect(
        screen.getByText(
          'The placeholders of "a.window" differ from the default language: expected [from, to], got [from].',
        ),
      ).toBeTruthy();

      // The reason «nothing was written» is named, and the row numbers are in place.
      expect(screen.getByText('This file cannot be applied as it is')).toBeTruthy();
      expect(screen.getByText('2')).toBeTruthy();
      expect(screen.getByText('5')).toBeTruthy();

      // ⛔ And the main thing: the click sends nothing — one call remains,
      // and it is the check.
      fireEvent.click(apply);
      expect(imports).toHaveLength(1);
      expect(imports[0]?.url).toContain('dryRun=true');
    },
    SlowEnvTimeout,
  );

  it(
    'без права System.ManageLocalization панелі немає зовсім',
    async () => {
      permissions = ['Document.View'];

      await show();

      // ⚠ We wait exactly for the `/me` response: without waiting, «no buttons» would
      // be true simply because the profile has not arrived yet.
      await waitFor(
        () => {
          expect(
            fetchMock.mock.calls.some(([input]) => /\/api\/v1\/me(\?|$)/.test(String(input))),
          ).toBe(true);
        },
        { timeout: SlowEnvTimeout },
      );

      // ⛔ Mutation proof: remove `if (!can(...)) return null` — both
      // buttons will appear for someone to whom the server answers `403`.
      await waitFor(
        () => {
          expect(screen.queryByRole('button', { name: /Import CSV/ })).toBeNull();
          expect(screen.queryByRole('button', { name: /Export CSV/ })).toBeNull();
        },
        { timeout: SlowEnvTimeout },
      );

      expect(document.querySelector('input[type="file"]')).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'окремого вибору мови CSV немає: мова береться з пропа, кнопки її називають',
    async () => {
      await show('kz');

      // ⛔ Mutation proof: bring back `Select` «CSV language» — the first `expect` turns red.
      expect(screen.queryByLabelText('CSV language')).toBeNull();
      expect(document.querySelector('[data-testid="ui-strings-csv-language"]')).toBeNull();

      await screen.findByRole('button', { name: 'Export CSV (Қазақша)' }, { timeout: SlowEnvTimeout });
      expect(screen.getByRole('button', { name: 'Import CSV… (Қазақша)' })).toBeTruthy();
    },
    SlowEnvTimeout,
  );

  it(
    'мова-еталон (English): кнопки на місці, але вимкнені, і пояснено чому',
    async () => {
      await show('en');

      const exportButton = (await screen.findByRole(
        'button',
        { name: /Export CSV/ },
        { timeout: SlowEnvTimeout },
      )) as HTMLButtonElement;

      // ⛔ Mutation proof: bring back `translationLanguages` without the reference filter / remove `disabled` —
      // every export of the reference gives 422 `uiStringCsvLanguage`.
      expect(exportButton.disabled).toBe(true);
      expect((screen.getByRole('button', { name: /Import CSV/ }) as HTMLButtonElement).disabled).toBe(true);
      expect(screen.getByTestId('ui-strings-csv-hint').textContent).toBe(
        'Choose a translation language to export or import CSV',
      );

      fireEvent.click(exportButton);
      expect(exportUrls).toHaveLength(0);
    },
    SlowEnvTimeout,
  );

  it(
    'вікно перегляду імпорту називає мову, у яку запишеться файл',
    async () => {
      await show('kz');
      await importButton();

      pick('kz.csv');

      const dialogLanguage = await screen.findByTestId(
        'ui-strings-import-language',
        {},
        { timeout: SlowEnvTimeout },
      );

      expect(dialogLanguage.textContent).toBe('The file will be written to language: Қазақша');
      expect(imports[0]?.url).toContain('lang=kz');
    },
    SlowEnvTimeout,
  );

  it(
    'експорт віддає файл з іменем, яке назвав сервер',
    async () => {
      await show('kz');

      fireEvent.click(
        await screen.findByRole('button', { name: /Export CSV/ }, { timeout: SlowEnvTimeout }),
      );

      await waitFor(() => expect(downloads).toHaveLength(1), { timeout: SlowEnvTimeout });

      expect(downloads[0]).toBe('ui-strings-ru.csv');
      expect(exportUrls[0]).toContain('lang=kz');
    },
    SlowEnvTimeout,
  );
});
