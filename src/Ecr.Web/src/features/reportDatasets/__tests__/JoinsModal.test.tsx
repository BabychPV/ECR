import { useState, type JSX } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { apiFetch } from '@/api/client';
import { TestProviders } from '@/test/render';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { addJoin, setMap, specFromTable, type DatasetSourceSchema, type DatasetSpec } from '../draftModel';
import { JoinsModal } from '../JoinsModal';

/** Діалог приєднань: додавання, стан вʼюхи цілі, кратність на збереженій чернетці, видалення. Тексти — із сіду. */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) =>
    (Catalog[key] ?? `⟦${key}⟧`).replace(/\{(\w+)\}/g, (match, name: string) =>
      params !== undefined && name in params ? String(params[name]) : match,
    ),
}));
vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: vi.fn(),
}));

const fetchMock = vi.mocked(apiFetch);

const schema: DatasetSourceSchema = {
  viewName: 'tbl_Land_Water_Intake',
  exists: true,
  columns: [
    { name: 'Source', kind: 'Text', typeName: 'nvarchar', isService: false, isCompanion: false },
    { name: 'Volume', kind: 'Number', typeName: 'decimal', isService: false, isCompanion: false },
  ],
};
const permitView: DatasetSourceSchema = {
  viewName: 'pt_Water',
  exists: true,
  columns: [{ name: '_PermitId', kind: 'Number', typeName: 'int', isService: true, isCompanion: false }],
};

function base(): DatasetSpec {
  return specFromTable('WaterIntake', { en: 'Water intake' }, null, { templateCode: 'Land', sheetCode: 'Water', tableCode: 'Intake', shape: 'Wide' }, schema);
}

function withPermit(): DatasetSpec {
  const spec = addJoin(base(), 1, {
    alias: 'permit',
    kind: 'PermitHeader',
    target: { permitType: 'Water' },
    keys: [{ source: 'Source', target: '_PermitId', from: null }],
  });
  return setMap(spec, [{ column: 'Source', source: 1 }], { kind: 'Column', column: 'Number', join: 'permit' });
}

function Harness({
  initial,
  canCheck,
  permitKeys,
}: {
  readonly initial: DatasetSpec;
  readonly canCheck: boolean;
  readonly permitKeys?: readonly { source: 'Row' | 'Header'; code: string }[];
}): JSX.Element {
  const [client] = useState(() => new QueryClient({ defaultOptions: { queries: { retry: false }, mutations: { retry: false } } }));
  const [spec, setSpec] = useState(initial);
  return (
    <TestProviders>
      <QueryClientProvider client={client}>
        <JoinsModal
          opened
          datasetId={7}
          spec={spec}
          ordinal={1}
          sourceColumns={schema.columns}
          permitKeys={permitKeys}
          canCheck={canCheck}
          readOnly={false}
          onClose={() => undefined}
          onChange={setSpec}
        />
        <output data-testid="spec">{JSON.stringify(spec)}</output>
      </QueryClientProvider>
    </TestProviders>
  );
}

function specNow(): DatasetSpec {
  return JSON.parse(screen.getByTestId('spec').textContent ?? '') as DatasetSpec;
}

beforeEach(() => {
  fetchMock.mockImplementation((path: string) => {
    if (path.startsWith('/api/v1/permit-types')) {
      return Promise.resolve({
        items: [{ code: 'Water', nameL10n: { values: { en: 'Water permit' } }, tables: [{ code: 'Limits', nameL10n: { values: { en: 'Limits' } } }] }],
        nextCursor: null,
      }) as never;
    }
    if (path === '/api/v1/registries') {
      return Promise.resolve([{ code: 'Basins', nameL10n: { values: { en: 'River basins' } } }]) as never;
    }
    return Promise.resolve(path.includes('/draft/check-join') ? { sourceRows: 10, unmatched: 2, duplicated: 1 } : permitView) as never;
  });
});
afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

describe('JoinsModal', () => {
  it('нове приєднання дозволу одразу має ключ: колонка рядка, а без неї — поле шапки', async () => {
    const user = userEvent.setup();
    const { unmount } = render(<Harness initial={base()} canCheck={false} permitKeys={[{ source: 'Row', code: 'Permit' }]} />);
    await user.click(screen.getByRole('button', { name: 'Add join' }));
    expect(specNow().sources[0]?.joins?.[0]?.keys).toEqual([{ source: 'Permit_Id', target: '_EntryId', from: null }]);
    unmount();

    render(<Harness initial={base()} canCheck={false} permitKeys={[{ source: 'Header', code: 'Permit' }]} />);
    await user.click(screen.getByRole('button', { name: 'Add join' }));
    expect(specNow().sources[0]?.joins?.[0]?.keys).toEqual([{ source: 'Permit_Id', target: '_EntryId', from: 'header' }]);
  });

  it('підказує коди типів дозволів і таблиць типу; ввести код руками теж можна', async () => {
    const user = userEvent.setup();
    render(<Harness initial={base()} canCheck={false} />);
    await user.click(screen.getByRole('button', { name: 'Add join' }));

    const code = screen.getByRole('textbox', { name: 'Permit type code' });
    await user.click(code);
    await user.click(await screen.findByRole('option', { name: 'Water · Water permit' }));
    expect(specNow().sources[0]?.joins?.[0]?.target).toEqual({ permitType: 'Water' });

    await user.clear(code);
    await user.type(code, 'Air');
    expect(specNow().sources[0]?.joins?.[0]?.target).toEqual({ permitType: 'Air' });
  });

  it('додає приєднання з вільним псевдонімом', async () => {
    const user = userEvent.setup();
    render(<Harness initial={base()} canCheck={false} />);

    expect(screen.getByText('This source has no joins.')).toBeTruthy();
    await user.click(screen.getByRole('button', { name: 'Add join' }));

    expect(specNow().sources[0]?.joins).toEqual([{ alias: 'join1', kind: 'PermitHeader', target: {}, keys: [] }]);
    expect(screen.getByText('No keys yet. A join needs at least one.')).toBeTruthy();
  });

  it('показує вʼюху цілі й питає її колонки з видом і кодом', async () => {
    render(<Harness initial={withPermit()} canCheck={false} />);

    expect(await screen.findByText('View rpt.pt_Water, columns: 1')).toBeTruthy();
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/report-datasets/join-columns?code=Water&kind=PermitHeader');
    expect(screen.getByText('Cells that take a column from this join: 1')).toBeTruthy();
  });

  it('інша таблиця документа: аркуш і таблиця, колонки — запитом колонок таблиці того самого шаблону', async () => {
    const sibling = addJoin(base(), 1, {
      alias: 'aux',
      kind: 'TemplateTable',
      target: { sheet: 'Water', table: 'Limits' },
      keys: [{ source: 'Source', target: '_RowKey', from: null }],
    });
    render(<Harness initial={sibling} canCheck={false} />);

    expect(await screen.findByText('View rpt.pt_Water, columns: 1')).toBeTruthy();
    expect(fetchMock).toHaveBeenCalledWith(
      '/api/v1/report-datasets/source-columns?templateCode=Land&sheetCode=Water&tableCode=Limits&shape=Wide',
    );
    expect((screen.getByRole('textbox', { name: 'Sheet code' }) as HTMLInputElement).value).toBe('Water');
    expect((screen.getByRole('textbox', { name: 'Table code' }) as HTMLInputElement).value).toBe('Limits');
    expect(screen.getByText(/^A table of the same template\./)).toBeTruthy();
  });

  it('кратність лічиться лише на збереженій чернетці', async () => {
    const user = userEvent.setup();
    const { unmount } = render(<Harness initial={withPermit()} canCheck={false} />);
    expect(screen.getByRole('button', { name: 'Count matches' }).hasAttribute('disabled')).toBe(true);
    expect(screen.getByText(/save your changes first/)).toBeTruthy();
    unmount();

    render(<Harness initial={withPermit()} canCheck />);
    await user.click(screen.getByRole('button', { name: 'Count matches' }));

    expect(await screen.findByText('Source rows: 10. Without a match: 2. With several matches: 1.')).toBeTruthy();
    expect(screen.getByText(/will appear in the dataset several times/)).toBeTruthy();
    expect(fetchMock).toHaveBeenCalledWith('/api/v1/report-datasets/7/draft/check-join', {
      method: 'POST',
      body: JSON.stringify({ sourceOrdinal: 1, alias: 'permit' }),
    });
  });

  it('дозвіл «на кінець місяця» ставиться на ключ дозволу й знімається', async () => {
    const user = userEvent.setup();
    render(<Harness initial={withPermit()} canCheck={false} />);

    const box = screen.getByRole('checkbox');
    expect((box as HTMLInputElement).checked).toBe(false);
    await user.click(box);
    expect(specNow().sources[0]?.joins?.[0]?.keys.map((key) => key.asOf)).toEqual(['periodEnd']);

    await user.click(screen.getByRole('checkbox'));
    expect(specNow().sources[0]?.joins?.[0]?.keys.map((key) => key.asOf)).toEqual([null]);
  });

  it('у джерелі «факт за дозволом» режиму «на кінець місяця» немає: дозвіл там уже за датою', () => {
    const fact = withPermit();
    const initial = { ...fact, sources: fact.sources.map((source) => ({ ...source, shape: 'PermitFact' as const })) };
    render(<Harness initial={initial} canCheck={false} />);

    expect(screen.queryByRole('checkbox')).toBeNull();
  });

  it('видалення приєднання очищує клітинку, що з нього брала', async () => {
    const user = userEvent.setup();
    render(<Harness initial={withPermit()} canCheck={false} />);

    await user.click(screen.getByRole('button', { name: 'Remove join permit' }));

    const source = specNow().sources[0];
    expect(source?.joins).toBeNull();
    expect(Object.keys(source?.map ?? {})).toEqual(['Volume']);
  });
});
