import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { useState } from 'react';
import { cleanup, fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import { chooseOption } from '@/test/mantineSelect';
import { renderWithQuery } from '@/test/render';
import { CreateNodeModal } from '../CreateNodeModal';
import { NaeStructurePage } from '../NaeStructurePage';
import { NodeAttributesForm } from '../NodeAttributesForm';
import { WhereUsed } from '../WhereUsed';

vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: vi.fn(),
}));
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, unknown>) => (params === undefined ? key : `${key} ${JSON.stringify(params)}`),
}));

const session = { permissions: ['Registry.View', 'Registry.EditData'] };
vi.mock('@/shared/session/useSession', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/session/useSession')>()),
  useSession: () => ({ data: { permissions: session.permissions } }),
}));

/**
 * Сторінка структури NAE: брама прав (без `Registry.EditData` - жодної дії зміни), вибір вузла з адреси, форма атрибутів
 * (автокод, успадкований регіон, район «-»), створення вузла, «Де використовується» (порожньо / перелік / збій).
 * Мережа - підмінений `apiFetch`: обробники сервера на цій лінії ще скелет, тож справжній e2e - окремо.
 */

const fields = [
  { id: 1, code: 'NaeCode', nameL10n: { values: { en: 'NAE code' } }, dataType: 'String', isRequired: true, levelCode: 'SRC', isReadOnly: false },
  { id: 2, code: 'RegionCode', nameL10n: { values: { en: 'Region code' } }, dataType: 'String', isRequired: false, levelCode: 'SRC', isReadOnly: true },
  { id: 3, code: 'AreaCode', nameL10n: { values: { en: 'Area code' } }, dataType: 'String', isRequired: false, levelCode: 'SRC', isReadOnly: true },
  { id: 4, code: 'SourceType', nameL10n: { values: { en: 'Source type' } }, dataType: 'String', isRequired: false, levelCode: 'SRC', isReadOnly: false },
];

const definition = { id: 9, code: 'NAE_TREE', codeMode: 'Auto', fields };

const levels = [
  { id: 1, ordinal: 1, code: 'REGION', name: { values: { en: 'Region' } }, isOptional: false, entryCount: 1 },
  { id: 2, ordinal: 2, code: 'SITE', name: { values: { en: 'Site' } }, isOptional: false, entryCount: 1, allowsSelfNesting: true },
  { id: 3, ordinal: 3, code: 'SRC', name: { values: { en: 'NAE' } }, isOptional: false, entryCount: 1 },
];

const treeNode = (over: Record<string, unknown>) => ({
  parentEntryId: null,
  ordinal: 1,
  validFrom: null,
  validTo: null,
  isActive: true,
  childCount: 0,
  isMatch: false,
  ...over,
});

const tree = {
  registryCode: 'NAE_TREE',
  isHierarchical: true,
  dataRevision: 1,
  levels,
  nodes: [
    treeNode({ id: 1, code: 'T-1', display: 'Atyrau', levelCode: 'REGION', childCount: 1 }),
    treeNode({ id: 2, code: 'T-2', display: 'Barge 7', levelCode: 'SITE', parentEntryId: 1, childCount: 1 }),
    treeNode({ id: 3, code: 'T-3', display: 'Pipe 1085', levelCode: 'SRC', parentEntryId: 2 }),
  ],
};

const detail = (id: number, values: Record<string, string | null>) => ({
  id,
  code: `T-${String(id)}`,
  displayL10n: { values: { en: `Name ${String(id)}` } },
  parentEntryId: id === 1 ? null : id - 1,
  values,
});

let references: unknown;
let referencesError: Error | null;
/** Who reads the changed values (F246). */
let readers: unknown;

beforeEach(() => {
  session.permissions = ['Registry.View', 'Registry.EditData'];
  references = { registryCode: 'NAE_TREE', entryId: 3, items: [], total: 0 };
  referencesError = null;
  readers = { total: 0, mayRead: 0, namesShown: true, items: [] };
  vi.mocked(apiFetch).mockReset();
  vi.mocked(apiFetch).mockImplementation((path: string, init?: RequestInit) => {
    if (path === '/api/v1/registries/system-codes') return Promise.resolve([{ role: 'nae.tree', code: 'NAE_TREE' }]) as never;
    if (path.endsWith('/definition')) return Promise.resolve(definition);
    if (path.endsWith('/hierarchy')) return Promise.resolve({ registryCode: 'NAE_TREE', isHierarchical: true, maxDepth: 6, levels });
    if (path.includes('/tree')) return Promise.resolve(tree);
    if (path.endsWith('/languages')) return Promise.resolve([{ code: 'en', nameNative: 'English', isDefault: true }]);
    if (path.includes('/value-readers')) return Promise.resolve(readers) as never;
    if (path.endsWith('/references')) return referencesError === null ? Promise.resolve(references) : Promise.reject(referencesError);
    if (path.endsWith('/entries') && init?.method === 'POST') return Promise.resolve({ id: 10 });
    const entry = /\/entries\/(\d+)$/.exec(path);
    if (entry !== null) {
      const id = Number(entry[1]);

      return Promise.resolve(detail(id, { NaeCode: id === 3 ? '1085' : null, RegionCode: 'ATYRAU', AreaCode: id === 1 ? '-' : 'ONSHORE' }));
    }

    return Promise.reject(new Error(`unexpected ${path}`));
  });
});

afterEach(cleanup);

function mountPage(search = '') {
  return renderWithQuery(
    <MemoryRouter initialEntries={[`/admin/permits/nae${search}`]}>
      <NaeStructurePage />
    </MemoryRouter>,
  );
}

const posts = () =>
  vi.mocked(apiFetch).mock.calls.filter(([, init]) => init?.method === 'POST').map(([path, init]) => ({ path, body: JSON.parse(String(init?.body)) as Record<string, unknown> }));

describe('NaeStructurePage', () => {
  it('?node= вибирає вузол: панель показує форму з даними запису, код - лише для читання', async () => {
    mountPage('?node=3');

    const form = await screen.findByRole('form', { name: 'permits.nae.form.editTitle' });
    expect((within(form).getByLabelText(/NAE code/) as HTMLInputElement).value).toBe('1085');
    const code = within(form).getByLabelText('registries.code') as HTMLInputElement;
    expect(code.readOnly).toBe(true);
    expect(code.value).toBe('T-3');
    // Регіон і район - значення сервера: видно текстом, полем вводу не є.
    expect(within(form).queryByLabelText(/Region code/)).toBeNull();
    expect(within(form).getByText('ATYRAU')).toBeTruthy();
    expect(within(form).getByText('ONSHORE')).toBeTruthy();
    expect(screen.getByTestId('tree-panel-move')).toBeTruthy();
  });

  it('технічний код запису не показується в рядках дерева', async () => {
    mountPage();

    await screen.findByRole('treeitem', { name: /Atyrau/ });
    expect(screen.queryByText('T-1')).toBeNull();
  });

  it('без Registry.EditData: дерево, пошук і панель є, а дій зміни немає (прибрані, не вимкнені)', async () => {
    session.permissions = ['Registry.View'];
    mountPage('?node=3');

    await screen.findByRole('form', { name: 'permits.nae.form.editTitle' });
    expect(document.querySelector('[data-nae-readonly]')).not.toBeNull();
    expect(screen.queryByTestId('tree-panel-move')).toBeNull();
    expect(screen.queryByRole('button', { name: 'common.save' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'treeEditor.retire.action' })).toBeNull();
    expect(screen.queryByRole('button', { name: /treeEditor\.addRoot/ })).toBeNull();
    expect((within(screen.getByRole('form')).getByLabelText(/NAE code/) as HTMLInputElement).closest('fieldset')?.disabled).toBe(true);
  });

  it('з правом: «Зберегти» вимкнена, доки нічого не змінено, і шле лише змінене поле', async () => {
    const user = userEvent.setup();
    mountPage('?node=3');
    const form = await screen.findByRole('form', { name: 'permits.nae.form.editTitle' });
    const save = within(form).getByRole('button', { name: 'common.save' }) as HTMLButtonElement;
    expect(save.disabled).toBe(true);

    const nae = within(form).getByLabelText(/NAE code/);
    await user.clear(nae);
    await user.type(nae, '1086');
    expect(save.disabled).toBe(false);
    await user.click(save);

    await waitFor(() => expect(posts()).toHaveLength(1));
    const [post] = posts();
    expect(post?.path).toBe('/api/v1/registries/NAE_TREE/entries');
    expect(post?.body).toMatchObject({ id: 3, levelCode: null, parentEntryId: 2, values: { NaeCode: '1086' } });
  });

  it('F246: a changed value that formulas read waits for the answer; "keep editing" sends nothing', async () => {
    readers = { total: 2, mayRead: 0, namesShown: false, items: [] };
    mountPage('?node=3');
    const form = await screen.findByRole('form', { name: 'permits.nae.form.editTitle' });
    fireEvent.change(within(form).getByLabelText(/NAE code/), { target: { value: '1086' } });
    fireEvent.submit(form);

    fireEvent.click(await screen.findByRole('button', { name: 'registries.readers.keepEditing' }));
    await waitFor(() => expect(document.querySelector('[data-value-readers]')).toBeNull());
    expect(posts()).toHaveLength(0);
    const asked = vi.mocked(apiFetch).mock.calls.map(([path]) => path).filter((path) => path.includes('/value-readers'));
    expect(asked).toEqual(['/api/v1/registries/NAE_TREE/value-readers?field=NaeCode']);

    fireEvent.submit(form);
    fireEvent.click(await screen.findByRole('button', { name: 'registries.readers.saveAnyway' }));
    await waitFor(() => expect(posts()).toHaveLength(1));
  });

  it('D01: the save names the version the node was opened with, and the next save the version read after it', async () => {
    let version = 'v1';
    const usual = vi.mocked(apiFetch).getMockImplementation()!;
    vi.mocked(apiFetch).mockImplementation(async (path: string, init?: RequestInit) => {
      const answer = await usual(path, init);
      if (path.endsWith('/entries') && init?.method === 'POST') version = 'v2';

      return (path.endsWith('/entries/3') ? { ...(answer as object), version } : answer) as never;
    });
    mountPage('?node=3');
    const form = await screen.findByRole('form', { name: 'permits.nae.form.editTitle' });
    const save = within(form).getByRole('button', { name: 'common.save' }) as HTMLButtonElement;

    fireEvent.change(within(form).getByLabelText(/NAE code/), { target: { value: '1086' } });
    fireEvent.submit(form);
    await waitFor(() => expect(posts()).toHaveLength(1));
    expect(posts()[0]?.body['baseVersion']).toBe('v1');

    // The form took over what the server answered: nothing is unsaved.
    await waitFor(() => expect(save.disabled).toBe(true));
    fireEvent.change(within(form).getByLabelText(/NAE code/), { target: { value: '1087' } });
    fireEvent.submit(form);
    await waitFor(() => expect(posts()).toHaveLength(2));
    expect(posts()[1]?.body['baseVersion']).toBe('v2');
  });
});

describe('CreateNodeModal', () => {
  const draftUnder = (parent: { id: number; label: string } | null) => ({
    parent: parent === null ? null : { ...parent, parentId: null, ordinal: 1 },
    level: { code: 'SRC', ordinal: 3, name: 'NAE', isOptional: false },
  });

  it('автокод: поля коду немає; регіон і район підказані від батька; створення шле код порожнім і рівень', async () => {
    const user = userEvent.setup();
    const onCreated = vi.fn();
    renderWithQuery(
      <MemoryRouter>
        <CreateNodeModal
          registryCode="NAE_TREE"
          registryId={9}
          codeAutomatic
          fields={fields as never}
          draft={draftUnder({ id: 2, label: 'Barge 7' })}
          onClose={vi.fn()}
          onCreated={onCreated}
        />
      </MemoryRouter>,
    );

    const form = await screen.findByRole('form');
    expect(within(form).queryByLabelText('registries.code')).toBeNull();
    // Регіон і район веде сервер: це текст, а не поле вводу.
    expect(within(form).queryByLabelText(/Region code/)).toBeNull();
    expect(within(form).queryByLabelText(/Area code/)).toBeNull();
    expect(within(form).getByText('Region code')).toBeTruthy();
    expect(within(form).getByText('Area code')).toBeTruthy();

    await user.type(await within(form).findByLabelText(/registries\.name/), 'Pipe 1090');
    await user.type(within(form).getByLabelText(/NAE code/), '36_pod');
    await user.click(within(form).getByRole('button', { name: 'common.save' }));

    await waitFor(() => expect(onCreated).toHaveBeenCalledWith(10));
    expect(posts()[0]?.body).toMatchObject({
      id: null,
      code: '',
      parentEntryId: 2,
      levelCode: 'SRC',
      display: { values: { en: 'Pipe 1090' } },
      values: { NaeCode: '36_pod' },
    });
    expect(Object.keys((posts()[0]?.body.values as Record<string, unknown>))).toEqual(['NaeCode']);
  });

  it('вузол іншого типу бачить лише свої поля: у регіоні немає номера NAE', async () => {
    renderWithQuery(
      <MemoryRouter>
        <CreateNodeModal
          registryCode="NAE_TREE"
          registryId={9}
          codeAutomatic
          fields={fields as never}
          draft={{ parent: null, level: { code: 'REGION', ordinal: 1, name: 'Region', isOptional: false } }}
          onClose={vi.fn()}
          onCreated={vi.fn()}
        />
      </MemoryRouter>,
    );

    const form = await screen.findByRole('form');
    expect(within(form).queryByLabelText(/NAE code/)).toBeNull();
    expect(within(form).queryByLabelText(/Source type/)).toBeNull();
    expect(form.querySelector('[data-nae-derived]')).toBeNull();
  });

  it('назва англійською обов’язкова: лише російська не пускає на сервер', async () => {
    const user = userEvent.setup();
    vi.mocked(apiFetch).mockImplementation((path: string) =>
      path.endsWith('/languages')
        ? Promise.resolve([
            { code: 'en', nameNative: 'English', isDefault: true },
            { code: 'ru', nameNative: 'Русский', isDefault: false },
            { code: 'kz', nameNative: 'Қазақша', isDefault: false },
          ])
        : path.endsWith('/hierarchy')
          ? Promise.resolve({ registryCode: 'NAE_TREE', isHierarchical: true, maxDepth: 6, levels })
          : Promise.reject(new Error(`unexpected ${path}`)),
    );
    renderWithQuery(
      <MemoryRouter>
        <CreateNodeModal
          registryCode="NAE_TREE"
          registryId={9}
          codeAutomatic
          fields={fields as never}
          draft={{ parent: null, level: { code: 'REGION', ordinal: 1, name: 'Region', isOptional: false } }}
          onClose={vi.fn()}
          onCreated={vi.fn()}
        />
      </MemoryRouter>,
    );

    const form = await screen.findByRole('form');
    // Три мови названі в діалозі.
    await user.type(await within(form).findByLabelText(/Русский/), 'Атырау');
    expect(within(form).getByLabelText(/Қазақша/)).toBeTruthy();
    await user.click(within(form).getByRole('button', { name: 'common.save' }));

    expect(within(form).getByText('permits.nae.form.nameRequired')).toBeTruthy();
    expect(posts()).toHaveLength(0);
  });

  it('тип нового вузла: лише дозволені під батьком рівні, у тому числі вкладення майданчика в майданчик', async () => {
    renderWithQuery(
      <MemoryRouter>
        <CreateNodeModal
          registryCode="NAE_TREE"
          registryId={9}
          codeAutomatic
          fields={fields as never}
          draft={{
            parent: { id: 2, label: 'Barge 7', parentId: 1, ordinal: 1, levelCode: 'SITE' },
            level: { code: 'SRC', ordinal: 3, name: 'NAE', isOptional: false },
          }}
          onClose={vi.fn()}
          onCreated={vi.fn()}
        />
      </MemoryRouter>,
    );

    const select = await screen.findByRole('textbox', { name: 'permits.nae.form.nodeType' });
    fireEvent.click(select);
    await waitFor(() => expect(screen.getAllByRole('option').map((option) => option.textContent)).toEqual(['NAE', 'Site']));
  });

  it('«Cancel» скидає вибраний тип: наступне відкриття - з типом, який пропонує батько (як X і Save)', async () => {
    const user = userEvent.setup();
    const draft = {
      parent: { id: 2, label: 'Barge 7', parentId: 1, ordinal: 1, levelCode: 'SITE' },
      level: { code: 'SRC', ordinal: 3, name: 'NAE', isOptional: false },
    };
    function Harness() {
      const [open, setOpen] = useState(true);

      return (
        <>
          <button type="button" onClick={() => setOpen(true)}>
            reopen
          </button>
          <CreateNodeModal
            registryCode="NAE_TREE"
            registryId={9}
            codeAutomatic
            fields={fields as never}
            draft={open ? draft : null}
            onClose={() => setOpen(false)}
            onCreated={vi.fn()}
          />
        </>
      );
    }
    renderWithQuery(
      <MemoryRouter>
        <Harness />
      </MemoryRouter>,
    );

    const select = (await screen.findByRole('textbox', { name: 'permits.nae.form.nodeType' })) as HTMLInputElement;
    await chooseOption(select, 'Site');
    expect(select.value).toBe('Site');

    await user.click(within(screen.getByRole('form')).getByRole('button', { name: 'common.cancel' }));
    await waitFor(() => expect(screen.queryByLabelText('permits.nae.form.nodeType')).toBeNull());

    fireEvent.click(screen.getByRole('button', { name: 'reopen', hidden: true }));
    const again = (await screen.findByRole('textbox', { name: 'permits.nae.form.nodeType' })) as HTMLInputElement;
    expect(again.value).toBe('NAE');
  });

  it('порожні обов’язкові поля (назва, номер NAE) не йдуть на сервер', async () => {
    const user = userEvent.setup();
    renderWithQuery(
      <MemoryRouter>
        <CreateNodeModal
          registryCode="NAE_TREE"
          registryId={9}
          codeAutomatic
          fields={fields as never}
          draft={draftUnder(null)}
          onClose={vi.fn()}
          onCreated={vi.fn()}
        />
      </MemoryRouter>,
    );

    const form = await screen.findByRole('form');
    await user.click(within(form).getByRole('button', { name: 'common.save' }));
    expect(posts()).toHaveLength(0);
    expect(within(form).getAllByText('permits.nae.form.fieldRequired')).toHaveLength(1);
    expect(within(form).getByText('permits.nae.form.nameRequired')).toBeTruthy();
  });
});

describe('NodeAttributesForm: відмова ділового ключа', () => {
  it('дубль ключа показується в формі, а не губиться', async () => {
    const user = userEvent.setup();
    const { EcrApiError } = await import('@/api/client');
    vi.mocked(apiFetch).mockImplementation((path: string, init?: RequestInit) => {
      if (path === '/api/v1/registries/system-codes') return Promise.resolve([{ role: 'nae.tree', code: 'NAE_TREE' }]) as never;
      if (path.endsWith('/languages')) return Promise.resolve([{ code: 'en', nameNative: 'English', isDefault: true }]);
      if (init?.method === 'POST') {
        return Promise.reject(
          new EcrApiError({
            status: 409,
            title: 'taken',
            errorCode: 'ECR-REG-4094',
            correlationId: 'c-1',
            extensions2: { messageKey: 'err.ECR-REG-4094.naeCodeTaken', naeCode: '0036_pod', regionCode: 'ATYRAU', areaCode: 'OFFSHORE', entryId: '501', entryCode: 'T-77' },
          } as never),
        );
      }

      return Promise.reject(new Error(`unexpected ${path}`));
    });
    const onOpenNode = vi.fn();
    renderWithQuery(
      <MemoryRouter>
        <NodeAttributesForm
          registryCode="NAE_TREE"
          registryId={9}
          codeAutomatic
          fields={fields as never}
          target={{ mode: 'create', parent: null, level: { code: 'SRC', ordinal: 3, name: 'NAE', isOptional: false } }}
          readOnly={false}
          onSaved={vi.fn()}
          onOpenNode={onOpenNode}
        />
      </MemoryRouter>,
    );

    const form = await screen.findByRole('form');
    await user.type(await within(form).findByLabelText(/registries\.name/), 'Pipe');
    await user.type(within(form).getByLabelText(/NAE code/), '36_pod');
    await user.click(within(form).getByRole('button', { name: 'common.save' }));

    // Відмова стоїть на полі номера NAE: номер, тримач, область, і посилання на вузол-тримач.
    const message = await within(form).findByText(/permits\.nae\.form\.naeCodeTaken \{/);
    expect(message.textContent).toContain('"naeCode":"0036_pod"');
    expect(message.textContent).toContain('"holder":"T-77"');
    expect(message.textContent).toContain('"region":"ATYRAU"');
    expect(message.textContent).toContain('"area":"OFFSHORE"');
    expect(message.closest('[data-error]')).not.toBeNull();
    await user.click(within(form).getByRole('button', { name: 'permits.nae.form.naeCodeTakenOpen' }));
    expect(onOpenNode).toHaveBeenCalledWith(501);
  });

  it('REGION: код регіону, чий каскад на джерела дав би дубль номера NAE, - відмова біля поля коду регіону', async () => {
    const user = userEvent.setup();
    const { EcrApiError } = await import('@/api/client');
    // Поля після f395edaf3: RegionCode/AreaCode - усіх рівнів і не лише для читання; вводяться на REGION/AREA.
    const regionFields = [
      { id: 2, code: 'RegionCode', nameL10n: { values: { en: 'Region code' } }, dataType: 'String', isRequired: false, levelCode: null, isReadOnly: false },
      { id: 3, code: 'AreaCode', nameL10n: { values: { en: 'Area code' } }, dataType: 'String', isRequired: false, levelCode: null, isReadOnly: false },
    ];
    vi.mocked(apiFetch).mockImplementation((path: string, init?: RequestInit) => {
      if (path === '/api/v1/registries/system-codes') return Promise.resolve([{ role: 'nae.tree', code: 'NAE_TREE' }]) as never;
      if (path.endsWith('/languages')) return Promise.resolve([{ code: 'en', nameNative: 'English', isDefault: true }]);
      if (init?.method === 'POST') {
        return Promise.reject(
          new EcrApiError({
            status: 409,
            title: 'taken',
            errorCode: 'ECR-REG-4094',
            correlationId: 'c-1',
            extensions2: { messageKey: 'err.ECR-REG-4094.naeCodeTaken', naeCode: '0036_pod', regionCode: 'MANGISTAU', areaCode: 'ONSHORE', entryId: '601', entryCode: 'T-88' },
          } as never),
        );
      }

      return Promise.reject(new Error(`unexpected ${path}`));
    });
    renderWithQuery(
      <MemoryRouter>
        <NodeAttributesForm
          registryCode="NAE_TREE"
          registryId={9}
          codeAutomatic
          fields={regionFields as never}
          target={{ mode: 'create', parent: null, level: { code: 'REGION', ordinal: 1, name: 'Region', isOptional: false } }}
          readOnly={false}
          onSaved={vi.fn()}
        />
      </MemoryRouter>,
    );

    const form = await screen.findByRole('form');
    await user.type(await within(form).findByLabelText(/registries\.name/), 'Mangistau');
    const region = within(form).getByLabelText(/Region code/);
    await user.type(region, 'MANGISTAU');
    await user.click(within(form).getByRole('button', { name: 'common.save' }));

    const message = await within(form).findByText(/permits\.nae\.form\.naeCodeTaken \{/);
    expect(message.textContent).toContain('"holder":"T-88"');
    // Відмова - саме на полі коду регіону (його опис помилки), а не лише сповіщенням.
    expect(region.getAttribute('aria-describedby') ?? '').toContain(message.closest('[id]')?.id ?? 'missing');
  });

  it('AN-161: виведені регіон і район показані лише на SRC; на EQUIP/SITE/REGION/AREA порожнього «—» немає', () => {
    // Поля всіх рівнів (як у живому NAE_TREE): сервер зберігає виведені коди лише на джерелах.
    const allLevelFields = [
      { id: 2, code: 'RegionCode', nameL10n: { values: { en: 'Region code' } }, dataType: 'String', isRequired: false, levelCode: null, isReadOnly: false },
      { id: 3, code: 'AreaCode', nameL10n: { values: { en: 'Area code' } }, dataType: 'String', isRequired: false, levelCode: null, isReadOnly: false },
    ];
    vi.mocked(apiFetch).mockImplementation((path: string) =>
      path.endsWith('/languages') ? Promise.resolve([{ code: 'en', nameNative: 'English', isDefault: true }]) : Promise.reject(new Error(`unexpected ${path}`)),
    );
    const derivedAt = (level: string): string[] => {
      const view = renderWithQuery(
        <MemoryRouter>
          <NodeAttributesForm
            registryCode="NAE_TREE"
            registryId={9}
            codeAutomatic
            fields={allLevelFields as never}
            target={{ mode: 'create', parent: null, level: { code: level, ordinal: 1, name: level, isOptional: false } }}
            readOnly={false}
            onSaved={vi.fn()}
          />
        </MemoryRouter>,
      );
      const codes = [...view.container.querySelectorAll('[data-nae-derived-field]')].map((el) => el.getAttribute('data-nae-derived-field') ?? '');
      view.unmount();

      return codes;
    };

    expect(derivedAt('SRC')).toEqual(['RegionCode', 'AreaCode']);
    expect(derivedAt('EQUIP')).toEqual([]);
    expect(derivedAt('SITE')).toEqual([]);
    expect(derivedAt('REGION')).toEqual([]);
    expect(derivedAt('AREA')).toEqual([]);
  });
});

describe('WhereUsed', () => {
  const mount = () =>
    renderWithQuery(
      <MemoryRouter>
        <WhereUsed registryCode="NAE_TREE" entryId={3} />
      </MemoryRouter>,
    );

  it('читає /references вузла; порожній перелік - явний порожній стан, а не «недоступно»', async () => {
    mount();

    expect(await screen.findByText('permits.nae.used.empty')).toBeTruthy();
    expect(document.querySelector('[data-nae-used]')?.getAttribute('data-nae-used')).toBe('empty');
    expect(vi.mocked(apiFetch).mock.calls.map(([path]) => path)).toContain('/api/v1/registries/NAE_TREE/entries/3/references');
  });

  it('перелік: дозвіл (посилання), тип, термін, кількість речовин', async () => {
    references = {
      registryCode: 'NAE_TREE',
      entryId: 3,
      total: 1,
      items: [{ kind: 'permit', permitId: 55, permitNumber: 'KZ-1', permitTypeCode: 'AIR', validFrom: '2026-01-01', validTo: '2027-01-01', substanceCount: 4 }],
    };
    mount();

    const link = await screen.findByRole('link', { name: 'KZ-1' });
    expect(link.getAttribute('href')).toBe('/admin/permits/55');
    const row = link.closest('tr')!;
    expect(within(row).getByText('AIR')).toBeTruthy();
    expect(within(row).getByText('4')).toBeTruthy();
    expect(document.querySelector('[data-nae-used]')?.getAttribute('data-nae-used')).toBe('list');
  });

  it('збій читання - відмова з «Повторити», а не порожній стан', async () => {
    referencesError = new Error('500');
    mount();

    await waitFor(() => expect(document.querySelector('[data-nae-used]')?.getAttribute('data-nae-used')).toBe('loading'));
    await waitFor(() => expect(screen.queryByText('permits.nae.used.empty')).toBeNull());
    expect(await screen.findByRole('alert')).toBeTruthy();
  });
});
