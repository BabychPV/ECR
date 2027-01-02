import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { apiFetch, EcrApiError } from '@/api/client';
import { TestProviders } from '@/test/render';
import { Catalog, catalogText } from '@/test/__tests__/a11yFixtures';
import { addColumn, removeColumn, specFromTable, updateColumn, type DatasetSourceSchema, type DatasetSpec } from '../draftModel';
import { contractChanged, PublishDatasetDialog } from '../PublishDatasetDialog';

/**
 * The publish dialog: the contract difference, a mandatory reason, a check refusal in place, a conflict. The texts are real, from the
 * seeds `RDS-report-datasets-ui.sql` and `RDS-report-dataset-checks.sql`.
 */
vi.mock('@/shared/i18n', async (importOriginal) => {
  const text = (key: string, params?: Record<string, string | number>): string => catalogText(key, params);
  return {
    ...(await importOriginal<typeof import('@/shared/i18n')>()),
    t: text,
    hasText: (key: string) => key in Catalog,
  };
});
vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: vi.fn(),
}));

const fetchMock = vi.mocked(apiFetch);

afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

const schema: DatasetSourceSchema = {
  viewName: 'tbl_Land_Water_Intake',
  exists: true,
  columns: [
    {
      name: 'Source',
      kind: 'Text',
      typeName: 'nvarchar',
      isService: false,
      isCompanion: false,
    },
    {
      name: 'Volume',
      kind: 'Number',
      typeName: 'decimal',
      isService: false,
      isCompanion: false,
    },
  ],
};

const published = specFromTable(
  'WaterIntake',
  { en: 'Water intake' },
  null,
  {
    templateCode: 'Land',
    sheetCode: 'Water',
    tableCode: 'Intake',
    shape: 'Wide',
  },
  schema,
);

/** A change the columns of the view do not show. */
const otherConsumer: DatasetSpec = { ...published, consumer: 'Annual report' };

function problem(status: number, errorCode: string, extensions: Record<string, unknown>): EcrApiError {
  return new EcrApiError({
    status,
    title: errorCode,
    errorCode,
    extensions2: extensions,
  } as never);
}

const okVerdict = { canPublish: true, diagnostics: [] };

/** The draft check on dialog opening (/draft/validate) answers with erdict, the other requests — other. */
function route(verdict: unknown, other: () => Promise<unknown>): void {
  fetchMock.mockImplementation(((url: string) => (url.endsWith('/draft/validate') ? Promise.resolve(verdict) : other())) as never);
}

function open(draft: DatasetSpec, base: DatasetSpec | null, onPublished = vi.fn(), onClose = vi.fn()): void {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false }, mutations: { retry: false } },
  });
  render(
    <TestProviders>
      <QueryClientProvider client={client}>
        <PublishDatasetDialog
          opened
          datasetId={7}
          viewName="ds_WaterIntake"
          draft={draft}
          published={base}
          rowVersion="AAAA"
          onClose={onClose}
          onPublished={onPublished}
        />
      </QueryClientProvider>
    </TestProviders>,
  );
}

describe('PublishDatasetDialog', () => {
  it('перша публікація називає кількість колонок і джерел', () => {
    open(published, null);

    expect(screen.getByText('First publication: the view is created with 2 columns from 1 source.')).toBeTruthy();
  });

  it('називає додані, прибрані й перетиповані колонки і застерігає про прибрані', () => {
    let draft = removeColumn(published, 'Source');
    draft = addColumn(draft, { code: 'Permit', kind: 'Text' });
    draft = updateColumn(draft, 'Volume', { kind: 'Text' });
    open(draft, published);

    expect(screen.getByText('New columns: Permit')).toBeTruthy();
    expect(screen.getByText('Removed columns: Source')).toBeTruthy();
    expect(screen.getByText('Column Volume changes type from Number to Text')).toBeTruthy();
    expect(screen.getByText(/A report that reads a removed column will fail/)).toBeTruthy();
  });

  it('без змін у колонках каже, що контракт той самий', () => {
    open(otherConsumer, published);

    expect(screen.getByText(/The columns of the view stay the same/)).toBeTruthy();
    expect(
      contractChanged({
        added: [],
        removed: [],
        retyped: [],
        reordered: false,
        sourcesBefore: 1,
        sourcesAfter: 1,
      }),
    ).toBe(false);
  });

  it('без причини не публікує; з причиною шле відмітку чернетки й обрізану причину', async () => {
    const user = userEvent.setup();
    const onPublished = vi.fn();
    const onClose = vi.fn();
    const result = {
      revision: 2,
      viewName: 'ds_WaterIntake',
      viewAction: 'Altered',
      viewWarning: null,
      diagnostics: [],
    };
    route(okVerdict, () => Promise.resolve(result));
    open(otherConsumer, published, onPublished, onClose);

    const submit = screen.getByRole('button', { name: 'Publish' });
    expect(submit.hasAttribute('disabled')).toBe(true);

    await user.type(screen.getByRole('textbox', { name: 'Reason' }), '  new permit column  ');
    await waitFor(() => expect(document.querySelector('[data-publish-checking]')).toBeNull());
    await user.click(submit);

    await waitFor(() => expect(onPublished).toHaveBeenCalledWith(result));
    expect(onClose).toHaveBeenCalled();
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/report-datasets/7/draft/publish', {
      method: 'POST',
      body: JSON.stringify({
        rowVersion: 'AAAA',
        reason: 'new permit column',
      }),
    });
  });

  it('відмову перевірки показує зауваженнями з місцем і лишає діалог відкритим', async () => {
    const user = userEvent.setup();
    const onPublished = vi.fn();
    route(okVerdict, () => Promise.reject(
      problem(422, 'ECR-RDS-0422', {
        messageKey: 'err.ECR-RDS-0422.invalid',
        diagnostics: [
          {
            level: 'Error',
            messageKey: 'rds.check.noSources',
            message: 'The dataset has no sources.',
            messageParams: null,
            sourceOrdinal: 2,
            columnCode: 'Volume',
          },
        ],
      }),
    ));
    open(otherConsumer, published, onPublished);

    await user.type(screen.getByRole('textbox', { name: 'Reason' }), 'why');
    await waitFor(() => expect(document.querySelector('[data-publish-checking]')).toBeNull());
    await user.click(screen.getByRole('button', { name: 'Publish' }));

    expect(await screen.findByText('The draft does not pass the check')).toBeTruthy();
    expect(screen.getByText('Source 2 · Volume:')).toBeTruthy();
    expect(screen.getByText(Catalog['rds.check.noSources'] ?? 'missing')).toBeTruthy();
    expect(onPublished).not.toHaveBeenCalled();
  });

  it('a draft equal to the published revision says so and cannot be published', async () => {
    const user = userEvent.setup();
    route(okVerdict, () => Promise.reject(new Error('publish must not be called')));
    const { name, ...rest } = published;
    open({ ...rest, description: null, name: { ...name } }, published);

    expect(document.querySelector('[data-publish-nothing]')?.textContent).toContain('There is nothing to publish');
    expect(screen.queryByText(/Only where the values come from/)).toBeNull();
    await user.type(screen.getByRole('textbox', { name: 'Reason' }), 'why');
    await waitFor(() => expect(document.querySelector('[data-publish-checking]')).toBeNull());
    expect(screen.getByRole('button', { name: 'Publish' }).hasAttribute('disabled')).toBe(true);
  });

  it('конфлікт забороняє публікувати повторно', async () => {
    const user = userEvent.setup();
    route(okVerdict, () => Promise.reject(
      problem(409, 'ECR-RDS-0409', {
        messageKey: 'err.ECR-RDS-0409.draftChanged',
      }),
    ));
    open(otherConsumer, published);

    await user.type(screen.getByRole('textbox', { name: 'Reason' }), 'why');
    await waitFor(() => expect(document.querySelector('[data-publish-checking]')).toBeNull());
    const submit = screen.getByRole('button', { name: 'Publish' });
    await user.click(submit);

    expect(await screen.findByText(/The draft was changed after you opened it/)).toBeTruthy();
    expect(submit.hasAttribute('disabled')).toBe(true);
  });

  it('перевіряє збережену чернетку при відкритті; з помилками «Опублікувати» вимкнена з поясненням і зауваженням на місці', async () => {
    const user = userEvent.setup();
    route(
      {
        canPublish: false,
        diagnostics: [
          {
            level: 'Error',
            messageKey: 'rds.check.noSources',
            message: 'The dataset has no sources.',
            messageParams: null,
            sourceOrdinal: 1,
            columnCode: 'Volume',
          },
        ],
      },
      () => Promise.reject(new Error('publish must not be called')),
    );
    open(otherConsumer, published);

    await waitFor(() => expect(fetchMock).toHaveBeenCalledWith('/api/v1/report-datasets/7/draft/validate', expect.anything()));
    expect(await screen.findByText(/Cannot be published: fix the errors below/)).toBeTruthy();
    expect(screen.getByText('Source 1 · Volume:')).toBeTruthy();

    await user.type(screen.getByRole('textbox', { name: 'Reason' }), 'why');
    const submit = screen.getByRole('button', { name: 'Publish' });
    expect(submit.hasAttribute('disabled')).toBe(true);
    expect(submit.getAttribute('title')).toMatch(/Cannot be published/);
  });

  it('поки перевірка йде, публікувати не можна; зауваження без помилок публікацію не блокують', async () => {
    const user = userEvent.setup();
    let finish: (value: unknown) => void = () => undefined;
    route(new Promise((resolve) => { finish = resolve; }), () => Promise.resolve({ revision: 3, viewName: 'v', viewAction: 'Altered', viewWarning: null, diagnostics: [] }));
    open(otherConsumer, published);

    await user.type(screen.getByRole('textbox', { name: 'Reason' }), 'why');
    expect(screen.getByRole('button', { name: 'Publish' }).hasAttribute('disabled')).toBe(true);
    expect(document.querySelector('[data-publish-checking]')).not.toBeNull();
    finish({ canPublish: true, diagnostics: [{ level: 'Warning', messageKey: 'rds.check.noSources', message: 'w', messageParams: null, sourceOrdinal: null, columnCode: null }] });
    expect(await screen.findByText('Remarks (publishing is possible)')).toBeTruthy();
    await waitFor(() => expect(screen.getByRole('button', { name: 'Publish' }).hasAttribute('disabled')).toBe(false));
  });
});