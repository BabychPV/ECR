import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MemoryRouter } from 'react-router-dom';
import { apiFetch, EcrApiError } from '@/api/client';
import { showDone } from '@/shared/ui/notify';
import { chooseOption } from '@/test/mantineSelect';
import { renderWithQuery } from '@/test/render';
import { AddRegionModal } from '../AddRegionModal';
import { NaeExcelImportPanel } from '../NaeExcelImportPanel';
import { NaeStructurePage } from '../NaeStructurePage';
import type { NaeTreeImportReport } from '../naeManualApi';

vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: vi.fn(),
  apiFetchResponse: vi.fn(() => Promise.resolve({ blob: () => Promise.resolve(new Blob(['x'])) })),
}));
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, unknown>) => (params === undefined ? key : `${key} ${JSON.stringify(params)}`),
}));

vi.mock('@/shared/ui/notify', async (importOriginal) => ({ ...(await importOriginal<typeof import('@/shared/ui/notify')>()), showDone: vi.fn() }));

const session = { permissions: ['Registry.View', 'Registry.EditData', 'Registry.EditDefinition', 'Registry.Publish'] };
vi.mock('@/shared/session/useSession', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/session/useSession')>()),
  useSession: () => ({ data: { permissions: session.permissions } }),
}));

/**
 * Структура НВ без AF: порожній стан із трьома шляхами, «Додати регіон» (тіло запиту), «Створити регіони з довідників»
 * лише для порожнього дерева (і розбір 422), майстер імпорту з Excel (перегляд -> застосування з відбитком, попередження).
 * Мережа - підмінений `apiFetch`: обробники сервера на цій лінії ще скелет, справжній прогін - `e2e/naeTreeManual.spec.ts`.
 */

const definition = { id: 9, code: 'NAE_TREE', codeMode: 'Auto', fields: [] };
const levels = [{ id: 1, ordinal: 1, code: 'REGION', name: { values: { en: 'Region' } }, isOptional: false, entryCount: 0 }];
const emptyTree = { registryCode: 'NAE_TREE', isHierarchical: true, dataRevision: 1, levels, nodes: [] };
const fullTree = {
  ...emptyTree,
  nodes: [
    { id: 1, code: 'T-1', display: 'Atyrau', levelCode: 'REGION', parentEntryId: null, ordinal: 1, validFrom: null, validTo: null, isActive: true, childCount: 0, isMatch: false },
  ],
};

let treeBody: unknown;
let definitionError: Error | null;
let seedError: Error | null;
let seedCreated: string[];

const problem = (status: number, detail: string, messageKey = 'err.ECR-REG-0422.naeTreeNotEmpty'): EcrApiError =>
  // errorCode обов'язковий у проблемі сервера: showApiError читає його (без нього - необроблена відмова в onError).
  new EcrApiError({
    type: 'about:blank',
    title: 'x',
    status,
    detail,
    errorCode: /ECR-[A-Z]+-\d+/.exec(messageKey)?.[0] ?? 'ECR-REG-0422',
    correlationId: 'c-1',
    extensions2: { messageKey },
  });

const calls = (path: string) =>
  vi.mocked(apiFetch).mock.calls.filter(([p]) => p === path).map(([, init]) => init as RequestInit | undefined);

beforeEach(() => {
  session.permissions = ['Registry.View', 'Registry.EditData', 'Registry.EditDefinition', 'Registry.Publish'];
  treeBody = emptyTree;
  definitionError = null;
  seedError = null;
  seedCreated = ['ATYRAU', 'MANGYSTAU'];
  vi.mocked(showDone).mockClear();
  vi.mocked(apiFetch).mockReset();
  vi.mocked(apiFetch).mockImplementation((path: string) => {
    if (path === '/api/v1/registries/system-codes') return Promise.resolve([{ role: 'air.region', code: 'LAND_REGION' }, { role: 'air.area', code: 'AIR_AREA' }, { role: 'nae.tree', code: 'NAE_TREE' }]);
    if (path === '/api/v1/nae-tree/roots') return Promise.resolve({ created: true, regionEntryId: 5, areaEntryId: null, registryCode: 'NAE_TREE', registryProvisioned: false });
    if (path === '/api/v1/nae-tree/seed-roots') {
      return seedError === null ? Promise.resolve({ created: seedCreated, registryCode: 'NAE_TREE', registryProvisioned: false, sourceRegistryCode: 'LAND_REGION' }) : Promise.reject(seedError);
    }
    if (path.includes('/registries/LAND_REGION/rows')) {
      return Promise.resolve({ items: [{ id: 1, code: 'KZ-ATY', display: 'Атырау' }, { id: 2, code: 'KZ-MAN', display: 'Мангистау' }], nextCursor: null, totalCount: 2 });
    }
    if (path.includes('/registries/AIR_AREA/rows')) {
      return Promise.resolve({ items: [{ id: 11, code: 'OFFSHORE', display: 'Offshore' }, { id: 12, code: 'ONSHORE', display: 'Onshore' }], nextCursor: null, totalCount: 2 });
    }
    if (/\/registries\/LAND_REGION\/entries\/\d+$/.test(path)) {
      const id = Number(path.split('/').pop());

      return Promise.resolve({ id, code: id === 2 ? 'KZ-MAN' : 'KZ-ATY', displayL10n: { values: { en: id === 2 ? 'Mangystau' : 'Atyrau', ru: 'x' } } });
    }
    if (path.endsWith('/definition')) return definitionError === null ? Promise.resolve(definition) : Promise.reject(definitionError);
    if (path.endsWith('/hierarchy')) return Promise.resolve({ registryCode: 'NAE_TREE', isHierarchical: true, maxDepth: 6, levels });
    if (path.includes('/tree')) return Promise.resolve(treeBody);
    if (path.endsWith('/languages')) return Promise.resolve([{ code: 'en', nameNative: 'English', isDefault: true }]);

    return Promise.reject(new Error(`unexpected ${path}`));
  });
});

afterEach(cleanup);

const mountPage = () =>
  renderWithQuery(
    <MemoryRouter initialEntries={['/admin/permits/nae']}>
      <NaeStructurePage />
    </MemoryRouter>,
  );

describe('порожнє дерево НВ', () => {
  it('показує три шляхи наповнення і дії', async () => {
    mountPage();

    const empty = await screen.findByText('permits.nae.manual.emptyTitle');
    expect(empty).toBeTruthy();
    for (const key of ['wayAf', 'wayExcel', 'wayManual']) {
      expect(screen.getByText(`permits.nae.manual.${key}`)).toBeTruthy();
    }
    // Кнопки одні, на панелі інструментів (людина 04.11): у порожньому стані їх немає, «Add top-level node» теж.
    expect(document.querySelectorAll('[data-nae-seed-roots]')).toHaveLength(1);
    expect(document.querySelectorAll('[data-nae-add-region-open]')).toHaveLength(1);
    expect(document.querySelectorAll('[data-nae-excel-open]')).toHaveLength(1);
    expect(document.querySelector('[data-nae-empty-add]')).toBeNull();
    expect(document.querySelector('[data-nae-empty-excel]')).toBeNull();
    expect(document.querySelector('[data-nae-empty] button')).toBeNull();
    expect(document.querySelector('[data-testid="tree-add-root"]')).toBeNull();
  });

  it('довідник створюється викликом (404), є EditDefinition, але немає Publish: підказка, без дій створення', async () => {
    session.permissions = ['Registry.View', 'Registry.EditData', 'Registry.EditDefinition'];
    definitionError = problem(404, 'no');
    mountPage();

    expect(await screen.findByText('permits.nae.import.hintAskAdmin')).toBeTruthy();
    expect(document.querySelector('[data-nae-seed-roots]')).toBeNull();
    expect(document.querySelector('[data-nae-add-region-open]')).toBeNull();
  });

  it('довідник уже є: досить EditData - «Додати регіон» і Excel доступні без EditDefinition/Publish', async () => {
    session.permissions = ['Registry.View', 'Registry.EditData'];
    mountPage();

    expect(await screen.findByText('permits.nae.manual.emptyTitle')).toBeTruthy();
    expect(document.querySelector('[data-nae-add-region-open]')).not.toBeNull();
    expect(document.querySelector('[data-nae-excel-open]')).not.toBeNull();
    expect(document.querySelector('[data-nae-seed-roots]')).not.toBeNull();
  });

  it('довідник ще не створено (404): ті самі три шляхи, якщо є EditDefinition і Publish', async () => {
    definitionError = problem(404, 'no');
    mountPage();

    expect(await screen.findByText('permits.nae.manual.emptyTitle')).toBeTruthy();
    expect(document.querySelector('[data-nae-seed-roots]')).not.toBeNull();
  });

  it('довідника немає і немає EditDefinition: лише підказка «до адміністратора», без дій створення', async () => {
    session.permissions = ['Registry.View', 'Registry.EditData'];
    definitionError = problem(404, 'no');
    mountPage();

    expect(await screen.findByText('permits.nae.import.hintAskAdmin')).toBeTruthy();
    expect(document.querySelector('[data-nae-seed-roots]')).toBeNull();
    expect(document.querySelector('[data-nae-add-region-open]')).toBeNull();
  });

  it('непорожнє дерево: «Створити регіони з довідників» не пропонується, «Додати регіон» лишається', async () => {
    treeBody = fullTree;
    mountPage();

    expect(await screen.findByText('Atyrau')).toBeTruthy();
    expect(document.querySelector('[data-nae-seed-roots]')).toBeNull();
    expect(screen.queryByText('permits.nae.manual.emptyTitle')).toBeNull();
    expect(document.querySelector('[data-nae-add-region-open]')).not.toBeNull();
  });

  it('seed-roots: успіх сповіщає про кількість, 422 - не падає й перечитує дерево', async () => {
    const user = userEvent.setup();
    mountPage();
    await user.click(await screen.findByText('permits.nae.manual.seed'));
    await waitFor(() => expect(calls('/api/v1/nae-tree/seed-roots')).toHaveLength(1));
    expect(calls('/api/v1/nae-tree/seed-roots')[0]?.method).toBe('POST');
    // Success says how many regions were created.
    await waitFor(() => expect(showDone).toHaveBeenCalledWith('permits.nae.manual.seeded {"count":2}'));

    seedError = problem(422, 'tree is not empty');
    await user.click(await screen.findByText('permits.nae.manual.seed'));
    await waitFor(() => expect(calls('/api/v1/nae-tree/seed-roots')).toHaveLength(2));
    // 422 не ламає сторінку: порожній стан лишається, кнопка знову доступна.
    expect(screen.getByText('permits.nae.manual.emptyTitle')).toBeTruthy();
    await waitFor(() => expect((document.querySelector('[data-nae-seed-roots]') as HTMLButtonElement).disabled).toBe(false));
  });
});

describe('NaeSeedRootsButton: nothing new', () => {
  it('seed-roots, що нічого не створив, сповіщає про це окремим повідомленням', async () => {
    seedCreated = [];
    const user = userEvent.setup();
    mountPage();
    await user.click(await screen.findByText('permits.nae.manual.seed'));
    await waitFor(() => expect(showDone).toHaveBeenCalledWith('permits.nae.manual.seededNone'));
  });
});

describe('AddRegionModal', () => {
  it('шле АНГЛІЙСЬКУ НАЗВУ регіону (не код запису), район і назви тілом POST /nae-tree/roots', async () => {
    const user = userEvent.setup();
    const onAdded = vi.fn();
    renderWithQuery(<AddRegionModal opened onClose={vi.fn()} onAdded={onAdded} />);

    const select = await screen.findByRole('textbox', { name: /permits\.nae\.manual\.region/ });
    await waitFor(() => expect((select as HTMLInputElement).value).toBe('Атырау (KZ-ATY)'));
    await chooseOption(select, 'Мангистау (KZ-MAN)');
    // Район - вибір зі списку AIR_AREA (людина 04.11), порожній варіант - лише регіон.
    const area = screen.getByRole('textbox', { name: /permits\.nae\.manual\.area$/ });
    await chooseOption(area, 'Offshore (OFFSHORE)');
    await user.type(screen.getByLabelText('permits.nae.manual.nameEn'), 'Mangystau shelf');
    await user.click(screen.getByText('permits.nae.manual.addRegionSubmit'));

    await waitFor(() => expect(calls('/api/v1/nae-tree/roots')).toHaveLength(1));
    expect(JSON.parse(String(calls('/api/v1/nae-tree/roots')[0]?.body))).toEqual({
      regionCode: 'Mangystau',
      areaCode: 'OFFSHORE',
      nameEn: 'Mangystau shelf',
      nameRu: null,
      nameKz: null,
    });
    await waitFor(() => expect(onAdded).toHaveBeenCalledWith(5, expect.objectContaining({ regionEntryId: 5 })));
  });

  /** ✎ PR9a огляд (LOW): поки код довідника регіонів невідомий, «Додати» вимкнено — інакше `/registries//entries/N`. */
  it('коди системних довідників ще не прийшли — кнопка вимкнена, нічого не шле', async () => {
    const base = vi.mocked(apiFetch).getMockImplementation()!;
    vi.mocked(apiFetch).mockImplementation((path: string, init?: RequestInit) =>
      path === '/api/v1/registries/system-codes' ? new Promise(() => undefined) : base(path, init),
    );
    renderWithQuery(<AddRegionModal opened onClose={vi.fn()} onAdded={vi.fn()} />);

    const submit = await screen.findByText('permits.nae.manual.addRegionSubmit');
    expect(submit.closest('button')?.disabled).toBe(true);
    expect(calls('/api/v1/nae-tree/roots')).toHaveLength(0);
  });
});

const report = (over: Partial<NaeTreeImportReport> = {}): NaeTreeImportReport => ({
  applied: false,
  canApply: true,
  droppedIssues: 0,
  fileSha256: 'abc',
  fingerprint: 'fp-1',
  issues: [
    { severity: 'warning', code: 'nameDiffers', row: 3, column: 'Name_En', naeCode: '1085', detail: 'x' },
    { severity: 'error', code: 'badCode', row: 4, column: 'NAE code', naeCode: null, detail: 'y' },
  ],
  levels: [{ levelCode: 'REGION', create: 2, existing: 1 }],
  registryCode: 'NAE_TREE',
  registryProvisioned: false,
  rowsRead: 7,
  sheetName: 'NAE',
  ...over,
});

describe('NaeExcelImportPanel', () => {
  let reply: NaeTreeImportReport;
  let applyError: Error | null;

  beforeEach(() => {
    reply = report({ issues: [{ severity: 'warning', code: 'nameDiffers', row: 3, column: 'Name_En', naeCode: '1085', detail: 'x' }] });
    applyError = null;
    vi.mocked(apiFetch).mockImplementation((path: string) => {
      if (path === '/api/v1/nae-tree/import/preview') return Promise.resolve(reply);
      if (path === '/api/v1/nae-tree/import/apply') {
        return applyError === null ? Promise.resolve({ ...reply, applied: true }) : Promise.reject(applyError);
      }

      return Promise.resolve({});
    });
  });

  const upload = async (user: ReturnType<typeof userEvent.setup>) => {
    const input = document.querySelector('input[type="file"]') as HTMLInputElement;
    await user.upload(input, new File(['x'], 'nae.xlsx'));
  };

  it('перегляд показує звіт і попередження, «Застосувати» передає відбиток перегляду', async () => {
    const user = userEvent.setup();
    renderWithQuery(<NaeExcelImportPanel onClose={vi.fn()} />);
    const applyButton = document.querySelector('[data-nae-excel-apply]') as HTMLButtonElement;
    expect(applyButton.disabled).toBe(true);

    await upload(user);
    await user.click(screen.getByText('permits.nae.manual.excel.preview'));

    expect(await screen.findByText('permits.nae.manual.excel.previewDone')).toBeTruthy();
    expect(document.querySelector('[data-nae-excel-issues="warning"]')?.textContent).toContain('permits.nae.manual.issue.nameDiffers');
    expect(document.querySelector('[data-nae-excel-issues="error"]')).toBeNull();
    await waitFor(() => expect(applyButton.disabled).toBe(false));

    await user.click(applyButton);
    await waitFor(() => expect(calls('/api/v1/nae-tree/import/apply')).toHaveLength(1));
    const form = calls('/api/v1/nae-tree/import/apply')[0]?.body as FormData;
    expect(JSON.parse(String(form.get('request')))).toEqual({ expectedFingerprint: 'fp-1' });
    expect((form.get('file') as File).name).toBe('nae.xlsx');
    expect(await screen.findByText('permits.nae.manual.excel.applied', { selector: '[role="status"]' })).toBeTruthy();
  });

  it('помилки у файлі блокують «Застосувати»', async () => {
    reply = report({ canApply: false });
    const user = userEvent.setup();
    renderWithQuery(<NaeExcelImportPanel onClose={vi.fn()} />);
    await upload(user);
    await user.click(screen.getByText('permits.nae.manual.excel.preview'));

    expect(await screen.findByText('permits.nae.manual.excel.hasErrors')).toBeTruthy();
    expect(document.querySelector('[data-nae-excel-issues="error"]')?.textContent).toContain('permits.nae.manual.issue.badCode');
    expect((document.querySelector('[data-nae-excel-apply]') as HTMLButtonElement).disabled).toBe(true);
  });

  it('інше 422 застосування (ECR-REG-0422): підказки «перегляд застарів» немає, перегляд лишається', async () => {
    applyError = problem(422, 'registry refused', 'err.ECR-REG-0422.other');
    const user = userEvent.setup();
    renderWithQuery(<NaeExcelImportPanel onClose={vi.fn()} />);
    await upload(user);
    await user.click(screen.getByText('permits.nae.manual.excel.preview'));
    const applyButton = document.querySelector('[data-nae-excel-apply]') as HTMLButtonElement;
    await waitFor(() => expect(applyButton.disabled).toBe(false));
    await user.click(applyButton);

    await waitFor(() => expect(calls('/api/v1/nae-tree/import/apply')).toHaveLength(1));
    expect(screen.queryByText('permits.nae.manual.excel.stale')).toBeNull();
    expect(document.querySelector('[data-nae-excel-report="preview"]')).not.toBeNull();
  });

  it('відбиток не збігся (422 regPlanChanged): перегляд скинуто з підказкою повторити', async () => {
    applyError = problem(422, 'plan changed', 'err.ECR-IMP-0422.regPlanChanged');
    const user = userEvent.setup();
    renderWithQuery(<NaeExcelImportPanel onClose={vi.fn()} />);
    await upload(user);
    await user.click(screen.getByText('permits.nae.manual.excel.preview'));
    const applyButton = document.querySelector('[data-nae-excel-apply]') as HTMLButtonElement;
    await waitFor(() => expect(applyButton.disabled).toBe(false));
    await user.click(applyButton);

    expect(await screen.findByText('permits.nae.manual.excel.stale')).toBeTruthy();
    expect(document.querySelector('[data-nae-excel-report]')).toBeNull();
    expect(applyButton.disabled).toBe(true);
  });

  it('«Download template» качає шаблон', async () => {
    const created = vi.fn(() => 'blob:t');
    URL.createObjectURL = created;
    URL.revokeObjectURL = vi.fn();
    const user = userEvent.setup();
    renderWithQuery(<NaeExcelImportPanel onClose={vi.fn()} />);
    await user.click(screen.getByText('permits.nae.manual.excel.template'));

    await waitFor(() => expect(created).toHaveBeenCalledTimes(1));
  });
});
