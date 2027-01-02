import type { JSX } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes, useLocation } from 'react-router-dom';
import { apiFetch, EcrApiError } from '@/api/client';
import { PermitPage } from '@/pages/admin/PermitPage';
import * as rowsApi from '@/features/registries/rows/api';
import type { RegistryBatchResult } from '@/features/registries/rows/api';
import { Catalog, catalogText } from '@/test/__tests__/a11yFixtures';
import { TestProviders } from '@/test/render';
import { hasUnsavedChanges } from '@/shared/ui/unsavedSources';
import * as permitsApi from '../../api/permitsApi';
import * as typesApi from '../../api/typesApi';
import { PermitSheetBindingsFlag } from '../../permitFeatures';
import { fakeImportServer, importResponse } from './importFixtures';
import { LimitsRegistry, page, permit, permitType, PlacesRegistry, rowsFor } from './permitFixtures';

/**
 * Екран дозволу (PM-07): шапка-форма, вкладки, життєвий цикл за станом і правами, форма рядка, вставка з Excel.
 * Тексти — справжні, із `09-seed.sql`.
 *
 * Мутаційні докази (виконано вручну запуском, кожну мутацію відновлено):
 * - `capabilities`: `editRows: mayEdit && !expired` → `editRows: mayEdit` валить 3 тести (rules, «закінчений: рядок
 *   лише читання», порожня таблиця закінченого);
 * - `updateRowItem`: `baseVersion: null` валить «наявний рядок» тут і в `model.test.ts`; без `PERMIT` у `newRowItem`
 *   валиться `model.test.ts`;
 * - `HeaderForm`: `rowVersion: ''` валить «збереження шле всю шапку з токеном»;
 * - `planImport`: `clean: true` валить 3 тести (рядок із нерозпізнаною клітинкою не має йти на запис);
 * - `PermitPage`: умова `{true && <Button Activate…` валить «чинний: Renew… … Activate… немає»;
 * - `RowDrawer`: `validateRow(…, undefined)` (рядок конфліктує сам із собою) валить 2 тести;
 * - `runImport`: без зупинки на відхиленому шматку валить «справжній запис зупиняється…» (`importRows.test.ts`).
 */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) => catalogText(key, params),
}));
vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: vi.fn(),
}));
vi.mock('@/features/permits/api/permitsApi', () => ({
  getPermit: vi.fn(),
  updatePermit: vi.fn(),
  activatePermit: vi.fn(),
  endPermit: vi.fn(),
  renewPermit: vi.fn(),
  deletePermit: vi.fn(),
}));
vi.mock('@/features/permits/api/typesApi', () => ({ getPermitType: vi.fn() }));
vi.mock('@/features/registries/rows/api', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/features/registries/rows/api')>()),
  getRegistryRows: vi.fn(),
  saveBatch: vi.fn(),
}));
const session = vi.hoisted(() => ({ permissions: [] as string[] }));
vi.mock('@/shared/session/useSession', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/session/useSession')>()),
  useSession: () => ({ data: { permissions: session.permissions, isSimulation: false } }),
}));

const getPermit = vi.mocked(permitsApi.getPermit);
const updatePermit = vi.mocked(permitsApi.updatePermit);
const activatePermit = vi.mocked(permitsApi.activatePermit);
const endPermit = vi.mocked(permitsApi.endPermit);
const renewPermit = vi.mocked(permitsApi.renewPermit);
const deletePermit = vi.mocked(permitsApi.deletePermit);
const saveBatch = vi.mocked(rowsApi.saveBatch);
const getRows = vi.mocked(rowsApi.getRegistryRows);

const Editor = ['Registry.View', 'Registry.EditData'];
const Viewer = ['Registry.View'];

function applied(clientRowId = 'save'): RegistryBatchResult {
  return {
    added: 1,
    applied: true,
    deleted: 0,
    dryRun: false,
    rows: [{ clientRowId, entryId: 99, errors: [], status: 'added', version: 'v99' }],
    unchanged: 0,
    updated: 0,
  };
}

let importServer = fakeImportServer();

beforeEach(() => {
  session.permissions = Editor;
  importServer = fakeImportServer();
  vi.mocked(apiFetch).mockImplementation((path: string, init?: RequestInit) =>
    // F246: nobody reads the changed values, so the save asks nothing.
    path.includes('/value-readers')
      ? (Promise.resolve({ total: 0, mayRead: 0, namesShown: true, items: [] }) as never)
      : (Promise.resolve(path === '/api/v1/units' ? [{ id: 7, code: 't/yr' }] : (importResponse(importServer, path, init) ?? [])) as never),
  );
  vi.mocked(typesApi.getPermitType).mockResolvedValue(permitType());
  // Як сервер: реєстри темпоральні, читання без `asOf` — відмова (`422 ECR-REQ-0422`, e2e-стенд 19.10).
  getRows.mockImplementation((code, query) =>
    query?.asOf === undefined
      ? Promise.reject(new Error('ECR-REQ-0422: asOf is required'))
      : Promise.resolve(rowsFor(code, query.parentEntryId)),
  );
  saveBatch.mockResolvedValue(applied());
});
afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

function Probe(): JSX.Element {
  const location = useLocation();
  return <output data-testid="url">{location.pathname + location.search}</output>;
}

async function open(url = '/admin/permits/5', over = permit()): Promise<void> {
  getPermit.mockResolvedValue(over);
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <TestProviders>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={[url]}>
          <Routes>
            <Route
              path="/admin/permits/:id"
              element={
                <>
                  <PermitPage />
                  <Probe />
                </>
              }
            />
            <Route
              path="/admin/permits"
              element={
                <>
                  <h1 className="ecr-route-heading" tabIndex={-1}>
                    Permits list
                  </h1>
                  <Probe />
                </>
              }
            />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </TestProviders>,
  );
  await screen.findByRole('heading', { level: 1, name: over.number });
}

const url = (): string => screen.getByTestId('url').textContent ?? '';

async function openLimits(over = permit()): Promise<void> {
  await open('/admin/permits/5?tab=Limits', over);
  await screen.findByText('Outfall A');
}

describe('шапка-форма', () => {
  it('чернетка з правом запису: групи полів зі значеннями', async () => {
    await open();
    const form = screen.getByRole('form', { name: 'Permit details' });
    expect(within(form).getByRole('textbox', { name: /^Number/ })).toHaveProperty('value', 'KZ-100');
    expect(within(form).getByRole('textbox', { name: /^Location/ })).toHaveProperty('value', 'Central facility');
    for (const legend of ['Identity', 'Dates and validity', 'Reporting forms']) {
      expect(within(form).getByText(legend)).toBeTruthy();
    }
    expect(within(form).getByRole('checkbox', { name: 'Form 300' })).toHaveProperty('checked', true);
    expect(within(form).getByRole('checkbox', { name: 'TOx' })).toHaveProperty('checked', false);
    expect(within(form).getByRole('button', { name: 'Save changes' })).toHaveProperty('disabled', true);
  });

  it('збереження шле всю шапку з токеном rowVersion і перезбирає форму з відповіді', async () => {
    updatePermit.mockResolvedValue(permit({ number: 'KZ-101', rowVersion: 'permit-rv-2' }));
    await open();
    const number = screen.getByRole('textbox', { name: /^Number/ });
    fireEvent.change(number, { target: { value: ' KZ-101 ' } });
    fireEvent.click(screen.getByRole('checkbox', { name: 'TOx' }));
    fireEvent.click(screen.getByRole('button', { name: 'Save changes' }));

    await waitFor(() => expect(updatePermit).toHaveBeenCalledTimes(1));
    expect(updatePermit).toHaveBeenCalledWith(5, {
      number: 'KZ-101',
      location: 'Central facility',
      issueDate: '2026-01-05',
      validFrom: '2026-02-01',
      validTo: '2027-02-01',
      actualEnd: null,
      reportingFlags: { form300: true, form301: false, form302: false, tox: true },
      rowVersion: 'permit-rv-1',
    });
    await waitFor(() => expect(screen.getByRole('textbox', { name: /^Number/ })).toHaveProperty('value', 'KZ-101'));
  });

  it('порожній номер не відправляється: помилка біля поля', async () => {
    await open();
    fireEvent.change(screen.getByRole('textbox', { name: /^Number/ }), { target: { value: '  ' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save changes' }));
    expect(await screen.findByText('Enter the permit number.')).toBeTruthy();
    expect(updatePermit).not.toHaveBeenCalled();
  });

  const further = [
    { code: 'Decision', nameL10n: { en: 'Decision number' }, dataType: 'String', required: true, value: null },
    { code: 'Copies', nameL10n: { en: 'Copies' }, dataType: 'Int', required: false, value: '3' },
    { code: 'Paper', nameL10n: { en: 'Paper copy' }, dataType: 'Bool', required: false, value: 'true' },
  ];

  it('fields without a role stand in "Further details": errors under the field, one save with the header', async () => {
    updatePermit.mockResolvedValue(permit({ fields: further, rowVersion: 'permit-rv-2' }));
    await open('/admin/permits/5', permit({ fields: further }));
    const group = screen.getByRole('group', { name: 'Further details' });
    fireEvent.change(within(group).getByRole('textbox', { name: /^Copies/ }), { target: { value: '1.5' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save changes' }));
    expect(within(group).getByText('Fill in this field.')).toBeTruthy();
    expect(within(group).getByText('Enter a whole number.')).toBeTruthy();
    expect(screen.getByRole('alert').textContent).toBe('Nothing was saved. Correct the marked fields: 2.');
    expect(updatePermit).not.toHaveBeenCalled();

    fireEvent.change(within(group).getByRole('textbox', { name: /^Decision number/ }), { target: { value: 'D-1' } });
    fireEvent.change(within(group).getByRole('textbox', { name: /^Copies/ }), { target: { value: '' } });
    fireEvent.click(within(group).getByRole('checkbox', { name: 'Paper copy' }));
    fireEvent.click(screen.getByRole('button', { name: 'Save changes' }));
    await waitFor(() => expect(updatePermit).toHaveBeenCalledTimes(1));
    expect(updatePermit.mock.calls[0]?.[1]).toMatchObject({ number: 'KZ-100', fields: { Decision: 'D-1', Copies: '', Paper: 'false' } });
  });

  // Playwright proves the ring and the order in a browser; here: nothing in the form needs a mouse.
  it('the whole header is filled and saved with the keyboard: the order of the form, Space on a flag, Enter to save', async () => {
    updatePermit.mockResolvedValue(permit({ fields: further, rowVersion: 'permit-rv-2' }));
    const user = userEvent.setup();
    await open('/admin/permits/5', permit({ fields: further }));
    const form = screen.getByRole('form');
    // The date fields are a chunk of their own: before it is loaded there is nothing to stop at.
    await waitFor(() => expect(within(form).queryByRole('status')).toBeNull());
    const at = (role: string, name: RegExp | string): HTMLElement => within(form).getByRole(role, { name });
    const visited: HTMLElement[] = [];
    const tabTo = async (target: HTMLElement): Promise<void> => {
      for (let i = 0; i < 40 && document.activeElement !== target; i++) {
        await user.tab();
        visited.push(document.activeElement as HTMLElement);
      }
      expect(document.activeElement).toBe(target);
    };

    at('textbox', /^Number/).focus();
    await tabTo(at('textbox', /^Location/));
    await user.keyboard('{Control>}a{/Control}South');
    await tabTo(at('textbox', /^Decision number/));
    await user.keyboard('D-1');
    await tabTo(at('textbox', /^Copies/));
    await user.keyboard('{Control>}a{/Control}4');
    await tabTo(at('checkbox', 'Paper copy'));
    await user.keyboard(' ');
    await tabTo(at('button', 'Discard changes'));
    await tabTo(at('button', 'Save changes'));
    // Once through the form: no stop outside it, none twice.
    expect(visited.every((element) => form.contains(element))).toBe(true);
    expect(new Set(visited).size).toBe(visited.length);
    expect(updatePermit).not.toHaveBeenCalled();

    await user.keyboard('{Enter}');
    await waitFor(() => expect(updatePermit).toHaveBeenCalledTimes(1));
    expect(updatePermit.mock.calls[0]?.[1]).toMatchObject({
      number: 'KZ-100',
      location: 'South',
      fields: { Decision: 'D-1', Copies: '4', Paper: 'false' },
    });
  });

  it('a required flag that was never saved can be saved as "No" without touching it', async () => {
    updatePermit.mockResolvedValue(permit({ rowVersion: 'permit-rv-2' }));
    await open('/admin/permits/5', permit({ fields: [{ code: 'Must', nameL10n: { en: 'Must copy' }, dataType: 'Bool', required: true, value: null }] }));
    fireEvent.click(screen.getByRole('button', { name: 'Save changes' }));
    await waitFor(() => expect(updatePermit).toHaveBeenCalledTimes(1));
    expect(updatePermit.mock.calls[0]?.[1]).toMatchObject({ fields: { Must: 'false' } });
  });

  it('a type without such fields has no such section; a finished permit shows the values', async () => {
    await open();
    expect(screen.queryByText('Further details')).toBeNull();
    cleanup();
    await open('/admin/permits/5', permit({ status: 'Expired', fields: further }));
    // A pair without a value isn't drawn (D15-06), like the other pairs of a finished permit.
    const text = screen.getByTestId('permit-further').textContent;
    expect(text).toMatch(/Copies.*3.*Paper copy.*Yes/);
    expect(text).not.toContain('Decision number');
  });

  it('a renewal asks for a required field the permit lacks and sends it', async () => {
    renewPermit.mockResolvedValue(permit({ id: 6 }));
    await open('/admin/permits/5?dialog=renew', permit({ status: 'Expired', fields: further }));
    const dialog = await screen.findByRole('dialog');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Create renewal' }));
    expect(within(dialog).getByText('Fill in this field.')).toBeTruthy();
    expect(renewPermit).not.toHaveBeenCalled();
    fireEvent.change(within(dialog).getByRole('textbox', { name: /^Decision number/ }), { target: { value: 'D-2' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Create renewal' }));
    await waitFor(() => expect(renewPermit).toHaveBeenCalledWith(5, { validTo: null, fields: { Decision: 'D-2' } }));
  });

  it('Discard повертає значення з сервера', async () => {
    await open();
    const number = screen.getByRole('textbox', { name: /^Number/ });
    fireEvent.change(number, { target: { value: 'ZZ' } });
    fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }));
    expect(screen.getByRole('textbox', { name: /^Number/ })).toHaveProperty('value', 'KZ-100');
  });

  it('says at the early end what saving does to the term (F432)', async () => {
    await open();
    const hint = screen.getByText(/saving shortens the term to this date\. If you clear it, enter the former term again/);
    const field = document.querySelector(`[aria-describedby~="${hint.id}"]`);
    expect(field).not.toBeNull();
  });

  it('закінчений дозвіл і глядач бачать перелік пар, а не форму', async () => {
    await open('/admin/permits/5', permit({ status: 'Expired', actualEnd: '2026-09-01' }));
    expect(screen.queryByRole('form')).toBeNull();
    expect(screen.queryByRole('button', { name: 'Save changes' })).toBeNull();
    expect(screen.getByText('KZ-100', { selector: 'dd' })).toBeTruthy();
    // U-4 (аудит 2026-11): тип — назвою мовою інтерфейсу, як у підзаголовку, а не кодом `WaterDischarge`.
    expect(screen.getByText('Water discharge', { selector: 'dd' })).toBeTruthy();
    expect(screen.queryByText('WaterDischarge', { selector: 'dd' })).toBeNull();
    expect(screen.getByText('This permit has expired and is read-only here')).toBeTruthy();
    cleanup();

    session.permissions = Viewer;
    await open('/admin/permits/5', permit({ status: 'Active' }));
    expect(screen.queryByRole('form')).toBeNull();
  });

  // U-1 (аудит 2026-11): панель Overview розмонтовувалась при перемиканні вкладок — правка шапки зникала мовчки.
  it('U-1: чернетка шапки переживає перемикання вкладок', async () => {
    await open();
    fireEvent.change(screen.getByRole('textbox', { name: /^Location/ }), { target: { value: 'X' } });

    // The table tabs come with the permit type: until it is read nobody knows which tables another tab shows.
    await screen.findByRole('tab', { name: /Limits/ });
    const tabs = within(screen.getByRole('tablist', { name: 'Permit sections' })).getAllByRole('tab');
    fireEvent.click(tabs[1]!);
    expect(await screen.findByText('Outfall A')).toBeTruthy();
    fireEvent.click(tabs[0]!);

    await waitFor(() => expect(screen.getByRole('textbox', { name: /^Location/ })).toHaveProperty('value', 'X'));
  });

  // U-1: вихід зі сторінки чи закриття вкладки браузера питає (UnsavedGuard читає `unsavedSources`).
  it('U-1: змінена шапка — джерело незбережених змін', async () => {
    await open();
    expect(hasUnsavedChanges()).toBe(false);

    fireEvent.change(screen.getByRole('textbox', { name: /^Number/ }), { target: { value: 'KZ-200' } });
    expect(hasUnsavedChanges()).toBe(true);

    fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }));
    expect(hasUnsavedChanges()).toBe(false);
  });

  // U-1: межі сервера (`PermitInput.MaxNumber` / `MaxLocation`) — у полі, а не тостом 422 після «Save».
  it('U-1: поля номера й місця обмежені межами сервера', async () => {
    await open();
    expect(screen.getByRole('textbox', { name: /^Number/ }).getAttribute('maxlength')).toBe('200');
    expect(screen.getByRole('textbox', { name: /^Location/ }).getAttribute('maxlength')).toBe('500');
  });
});

describe('вкладки', () => {
  it('Overview, по вкладці на таблицю з лічильником; перемикання міняє ?tab=', async () => {
    await open();
    // The table tabs come with the permit type: until it is read nobody knows which tables another tab shows.
    await screen.findByRole('tab', { name: /Limits/ });
    const tabs = within(screen.getByRole('tablist', { name: 'Permit sections' })).getAllByRole('tab');
    expect(tabs.map((tab) => tab.textContent)).toEqual(['Overview', 'Limits2', 'Places1', 'Used in']);
    expect(url()).toBe('/admin/permits/5');

    fireEvent.click(tabs[1]!);
    expect(await screen.findByText('Outfall A')).toBeTruthy();
    expect(url()).toBe('/admin/permits/5?tab=Limits');
    expect(screen.getByText('Sum of all rows: 2')).toBeTruthy();

    fireEvent.click(tabs[0]!);
    expect(await screen.findByRole('form', { name: 'Permit details' })).toBeTruthy();
    expect(url()).toBe('/admin/permits/5');
  });

  it('невідома вкладка в адресі відкриває Overview', async () => {
    await open('/admin/permits/5?tab=Nope');
    expect(screen.getByRole('form', { name: 'Permit details' })).toBeTruthy();
  });

  it('таблиця читається з реєстру PRM_… з батьком-дозволом', async () => {
    await openLimits();
    expect(getRows).toHaveBeenCalledWith(
      LimitsRegistry,
      expect.objectContaining({ parentEntryId: 5, asOf: expect.stringMatching(/^\d{4}-\d{2}-\d{2}$/) as string }),
    );
  });

  it('порожня таблиця: підказка додати рядок; для закінченого — що лише читання', async () => {
    getRows.mockResolvedValue(page([]));
    await open('/admin/permits/5?tab=Limits');
    expect(await screen.findByText('No rows in Limits yet')).toBeTruthy();
    expect(screen.getByText('Add the first row by hand, or paste a block of rows from Excel.')).toBeTruthy();
    cleanup();

    await open('/admin/permits/5?tab=Limits', permit({ status: 'Expired' }));
    expect(await screen.findByText('This permit is read-only here, so rows cannot be added.')).toBeTruthy();
  });

  it('порожня таблиця: заголовок стану - h2 під h1 (axe heading-order, P3-N8)', async () => {
    getRows.mockResolvedValue(page([]));
    await open('/admin/permits/5?tab=Limits');
    const title = await screen.findByText('No rows in Limits yet');
    expect(title.tagName).toBe('H2');
  });

  it('Overview: підсумки таблиць, смуга чернетки; «Read by» (прив’язки) сховано прапорцем', async () => {
    await open();
    expect(screen.getByText('Draft - sheets do not read this permit yet')).toBeTruthy();
    expect(screen.queryByRole('heading', { name: 'Read by' })).toBeNull();
    expect(screen.queryByText('No sheet reads this permit yet.')).toBeNull();
    expect(screen.getByText('30')).toBeTruthy();
    expect(screen.getByText('Rows: 2')).toBeTruthy();
  });

  it('Overview з увімкненим прапорцем прив’язок: «Read by» без листів', async () => {
    localStorage.setItem(PermitSheetBindingsFlag, 'on');
    try {
      await open();
      expect(screen.getByText('No sheet reads this permit yet.')).toBeTruthy();
    } finally {
      localStorage.removeItem(PermitSheetBindingsFlag);
    }
  });
});

describe('життєвий цикл за станом і правами', () => {
  const buttons = (): string[] => screen.queryAllByRole('button').map((button) => button.textContent ?? '');

  it('чернетка: Activate… і меню з Delete draft…; Renew… немає', async () => {
    await open();
    expect(buttons()).toContain('Activate…');
    expect(buttons()).not.toContain('Renew…');
    fireEvent.click(screen.getByRole('button', { name: 'More' }));
    expect(await screen.findByRole('menuitem', { name: 'Delete draft…' })).toBeTruthy();
    expect(screen.queryByRole('menuitem', { name: 'End this permit early…' })).toBeNull();
  });

  it('чинний: Renew… і меню з End this permit early…; Activate… немає', async () => {
    await open('/admin/permits/5', permit({ status: 'Active', endsInDays: 400 }));
    expect(buttons()).toContain('Renew…');
    expect(buttons()).not.toContain('Activate…');
    fireEvent.click(screen.getByRole('button', { name: 'More' }));
    expect(await screen.findByRole('menuitem', { name: 'End this permit early…' })).toBeTruthy();
    expect(screen.queryByRole('menuitem', { name: 'Delete draft…' })).toBeNull();
  });

  it('закінчений: лише Renew…; без права запису — жодної дії', async () => {
    await open('/admin/permits/5', permit({ status: 'Expired' }));
    expect(buttons()).toContain('Renew…');
    expect(screen.queryByRole('button', { name: 'More' })).toBeNull();
    cleanup();

    session.permissions = Viewer;
    await open('/admin/permits/5', permit({ status: 'Active' }));
    for (const label of ['Renew…', 'Activate…', 'More']) expect(buttons()).not.toContain(label);
  });

  it('скорий кінець чинного: смуга з Renew…', async () => {
    await open('/admin/permits/5', permit({ status: 'Active', endsInDays: 30 }));
    expect(screen.getByText(/^Ends in 30 days/)).toBeTruthy();
  });

  it('?dialog= для недоступної дії ігнорується', async () => {
    await open('/admin/permits/5?dialog=end');
    expect(screen.queryByRole('dialog')).toBeNull();
  });

  it('Activate: підтвердження викликає activatePermit(5)', async () => {
    activatePermit.mockResolvedValue(permit({ status: 'Active' }));
    await open();
    fireEvent.click(screen.getAllByRole('button', { name: 'Activate…' })[0]!);
    const dialog = await screen.findByRole('dialog', { name: 'Activate permit KZ-100?' });
    // U-4 (аудит 2026-11): у реченні діалогу — назва типу, а не код.
    expect(dialog.textContent).toContain('Water discharge');
    expect(dialog.textContent).not.toContain('WaterDischarge');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Activate' }));
    await waitFor(() => expect(activatePermit).toHaveBeenCalledWith(5));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });

  it('відмова сервера не закриває екран: дозвіл перечитується, діалог знято', async () => {
    activatePermit.mockRejectedValue(new EcrApiError({ status: 409, title: 't', errorCode: 'ECR-PRM-4092', messageKey: 'err.ECR-PRM-4092.overlap', detail: 'x' } as never));
    await open();
    fireEvent.click(screen.getAllByRole('button', { name: 'Activate…' })[0]!);
    fireEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Activate' }));
    await waitFor(() => expect(activatePermit).toHaveBeenCalled());
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    expect(getPermit.mock.calls.length).toBeGreaterThan(1);
  });

  it('End: причина від 10 символів, endDate — null (сьогодні на сервері)', async () => {
    endPermit.mockResolvedValue(permit({ status: 'Expired' }));
    await open('/admin/permits/5', permit({ status: 'Active', endsInDays: 400 }));
    fireEvent.click(screen.getByRole('button', { name: 'More' }));
    fireEvent.click(await screen.findByRole('menuitem', { name: 'End this permit early…' }));
    const dialog = await screen.findByRole('dialog');
    const confirm = within(dialog).getByRole('button', { name: 'End permit' });
    const reason = within(dialog).getByRole('textbox', { name: /Reason/ });

    fireEvent.change(reason, { target: { value: 'short' } });
    expect(confirm).toHaveProperty('disabled', true);
    fireEvent.change(reason, { target: { value: 'Operations stopped for good' } });
    expect(confirm).toHaveProperty('disabled', false);
    fireEvent.click(confirm);
    await waitFor(() => expect(endPermit).toHaveBeenCalledWith(5, { endDate: null, reason: 'Operations stopped for good' }));
  });

  it('End з меню «More»: Esc повертає фокус на кнопку «More», а не на BODY (P3-F2)', async () => {
    await open('/admin/permits/5', permit({ status: 'Active', endsInDays: 400 }));
    const more = screen.getByRole('button', { name: 'More' });
    fireEvent.click(more);
    const item = await screen.findByRole('menuitem', { name: 'End this permit early…' });
    item.focus();
    fireEvent.click(item);
    const dialog = await screen.findByRole('dialog');
    await waitFor(() => expect(document.querySelector('[role="menuitem"]')).toBeNull());

    fireEvent.keyDown(dialog, { key: 'Escape' });

    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole('button', { name: 'More' })));
  });

  it('Delete draft з меню «More»: Cancel повертає фокус на «More» (PA2-U-01)', async () => {
    await open();
    fireEvent.click(screen.getByRole('button', { name: 'More' }));
    const item = await screen.findByRole('menuitem', { name: 'Delete draft…' });
    item.focus();
    fireEvent.click(item);
    const dialog = await screen.findByRole('dialog');
    await waitFor(() => expect(document.querySelector('[role="menuitem"]')).toBeNull());

    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }));

    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole('button', { name: 'More' })));
  });

  it('успішний Confirm «Activate» і «End permit» не лишає фокус на BODY (PA2-U-01)', async () => {
    activatePermit.mockResolvedValue(permit({ status: 'Active' }));
    await open();
    fireEvent.click(screen.getAllByRole('button', { name: 'Activate…' })[0]!);
    fireEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Activate' }));
    await waitFor(() => expect(activatePermit).toHaveBeenCalled());
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    await waitFor(() => expect(document.activeElement).not.toBe(document.body));
    cleanup();

    endPermit.mockResolvedValue(permit({ status: 'Expired' }));
    await open('/admin/permits/5', permit({ status: 'Active', endsInDays: 400 }));
    fireEvent.click(screen.getByRole('button', { name: 'More' }));
    const item = await screen.findByRole('menuitem', { name: 'End this permit early…' });
    item.focus();
    fireEvent.click(item);
    const dialog = await screen.findByRole('dialog');
    fireEvent.change(within(dialog).getByRole('textbox', { name: /Reason/ }), { target: { value: 'Operations stopped for good' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'End permit' }));
    await waitFor(() => expect(endPermit).toHaveBeenCalled());
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    await waitFor(() => expect(document.activeElement).not.toBe(document.body));
  });

  // P3-1: Renew / Delete закривають діалог РАЗОМ із переходом на іншу сторінку; фокус має опинитись на `h1` сторінки-призначення
  // (а не на «More»/Renew…, що зникли, і не на BODY). Реальний порядок: Confirm -> навігація -> нова сторінка змонтована -> фокус.
  // Мутаційний доказ (вручну, відновлено): прибрати виклик `focusHeadingAfterNavigation` у `LifecycleDialogs` - обидва тести червоні.
  it('успішний Renew: фокус на заголовку нової чернетки, не на BODY і не на зниклій кнопці', async () => {
    renewPermit.mockResolvedValue(permit({ id: 6, number: 'KZ-100-R1', status: 'Draft' }));
    await open('/admin/permits/5', permit({ status: 'Active', endsInDays: 400 }));
    getPermit.mockImplementation((id) =>
      Promise.resolve(id === 6 ? permit({ id: 6, number: 'KZ-100-R1', status: 'Draft' }) : permit({ status: 'Active', endsInDays: 400 })),
    );
    const renew = screen.getByRole('button', { name: 'Renew…' });
    fireEvent.click(renew);
    fireEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Create renewal' }));

    await waitFor(() => expect(url()).toBe('/admin/permits/6'));
    const heading = await screen.findByRole('heading', { level: 1, name: 'KZ-100-R1' });
    await waitFor(() => expect(document.activeElement).toBe(heading));
    expect(heading.classList.contains('ecr-route-heading')).toBe(true);
  });

  it('успішний Delete draft: фокус на заголовку переліку, не на BODY', async () => {
    deletePermit.mockResolvedValue(undefined);
    await open();
    fireEvent.click(screen.getByRole('button', { name: 'More' }));
    const item = await screen.findByRole('menuitem', { name: 'Delete draft…' });
    item.focus();
    fireEvent.click(item);
    fireEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Delete draft' }));

    await waitFor(() => expect(url()).toBe('/admin/permits'));
    const heading = await screen.findByRole('heading', { level: 1, name: 'Permits list' });
    await waitFor(() => expect(document.activeElement).toBe(heading));
  });

  it('Cancel у діалозі Renew повертає фокус на «Renew…», а Esc у Delete draft - на «More»', async () => {
    await open('/admin/permits/5', permit({ status: 'Active', endsInDays: 400 }));
    const renew = screen.getByRole('button', { name: 'Renew…' });
    renew.focus();
    fireEvent.click(renew);
    fireEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Cancel' }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Renew…' })));
    expect(renewPermit).not.toHaveBeenCalled();
    cleanup();

    await open();
    fireEvent.click(screen.getByRole('button', { name: 'More' }));
    const item = await screen.findByRole('menuitem', { name: 'Delete draft…' });
    item.focus();
    fireEvent.click(item);
    fireEvent.keyDown(await screen.findByRole('dialog'), { key: 'Escape' });
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole('button', { name: 'More' })));
    expect(deletePermit).not.toHaveBeenCalled();
  });

  it('Renew відкриває нову чернетку; Delete draft повертає до переліку', async () => {
    renewPermit.mockResolvedValue(permit({ id: 6, status: 'Draft' }));
    await open('/admin/permits/5', permit({ status: 'Active', endsInDays: 400 }));
    fireEvent.click(screen.getByRole('button', { name: 'Renew…' }));
    fireEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Create renewal' }));
    await waitFor(() => expect(url()).toBe('/admin/permits/6'));
    cleanup();

    deletePermit.mockResolvedValue(undefined);
    await open();
    fireEvent.click(screen.getByRole('button', { name: 'More' }));
    fireEvent.click(await screen.findByRole('menuitem', { name: 'Delete draft…' }));
    fireEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Delete draft' }));
    await waitFor(() => expect(deletePermit).toHaveBeenCalledWith(5));
    await waitFor(() => expect(url()).toBe('/admin/permits'));
  });
});

describe('форма рядка', () => {
  const nameBox = () => screen.getByRole('textbox', { name: /^Name/ });
  const annualBox = () => screen.getByRole('textbox', { name: /^Annual volume/ });

  async function addRow(): Promise<void> {
    await openLimits();
    fireEvent.click(screen.getByRole('button', { name: 'Add row' }));
    await screen.findByRole('dialog', { name: 'New row' });
  }

  it('порожній рядок: обов’язкові позначено, пакет не йде', async () => {
    await addRow();
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText('Fill in the required fields.')).toBeTruthy();
    expect(screen.getAllByText('Required').length).toBeGreaterThanOrEqual(2);
    expect(saveBatch).not.toHaveBeenCalled();
  });

  it('дубль ключа проти наявних рядків: повідомлення зі стовпцями, пакет не йде', async () => {
    await addRow();
    fireEvent.change(nameBox(), { target: { value: 'Outfall A' } });
    fireEvent.change(annualBox(), { target: { value: '1' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText('This permit already has a row with the same Name.')).toBeTruthy();
    expect(saveBatch).not.toHaveBeenCalled();
  });

  it('нечислове значення — помилка біля поля', async () => {
    await addRow();
    fireEvent.change(nameBox(), { target: { value: 'C' } });
    fireEvent.change(annualBox(), { target: { value: '12abc' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText('Enter a number, for example 12.5.')).toBeTruthy();
    expect(saveBatch).not.toHaveBeenCalled();
  });

  it('новий рядок: PERMIT = id дозволу, число з комою іде з крапкою, dryRun=false', async () => {
    await addRow();
    fireEvent.change(nameBox(), { target: { value: 'Outfall C' } });
    fireEvent.change(annualBox(), { target: { value: '5,5' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    await waitFor(() => expect(saveBatch).toHaveBeenCalledTimes(1));
    expect(saveBatch).toHaveBeenCalledWith(
      LimitsRegistry,
      [{ clientRowId: 'save', op: 'upsert', id: null, code: null, baseVersion: null, values: { PERMIT: '5', Name: 'Outfall C', Annual: '5.5', Active: 'false' } }],
      false,
    );
    await waitFor(() => expect(screen.queryByRole('dialog', { name: 'New row' })).toBeNull());
  });

  it('відмова сервера по полю лишає шторку відкритою й показує текст біля поля', async () => {
    saveBatch.mockResolvedValue({
      added: 0,
      applied: false,
      deleted: 0,
      dryRun: false,
      rows: [{ clientRowId: 'save', entryId: null, errors: [{ errorCode: 'ECR-REG-4221', field: 'Name', messageKey: 'permits.page.row.required', params: {} }], status: 'error', version: null }],
      unchanged: 0,
      updated: 0,
    });
    await addRow();
    fireEvent.change(nameBox(), { target: { value: 'Outfall C' } });
    fireEvent.change(annualBox(), { target: { value: '1' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText('The row was not saved. Check the fields and try again.')).toBeTruthy();
    expect(screen.getByRole('dialog', { name: 'New row' })).toBeTruthy();
  });

  it('сервер відхилив значення списку NAE не рівня SRC (200, applied=false): текст біля цього поля, шторка відкрита, «збережено» немає', async () => {
    saveBatch.mockResolvedValue({
      added: 0,
      applied: false,
      deleted: 0,
      dryRun: false,
      rows: [
        {
          clientRowId: 'save',
          entryId: null,
          errors: [
            {
              errorCode: 'ECR-REG-0422',
              field: 'Substance',
              messageKey: 'err.ECR-REG-0422.naeSourceRequired',
              params: { field: 'Substance', value: '7', entryCode: 'T-7', level: 'REGION' },
            },
          ],
          status: 'error',
          version: null,
        },
      ],
      unchanged: 0,
      updated: 0,
    });
    await addRow();
    fireEvent.change(nameBox(), { target: { value: 'Outfall C' } });
    fireEvent.change(annualBox(), { target: { value: '1' } });
    fireEvent.click(screen.getByRole('button', { name: 'Save' }));

    const dialog = await screen.findByRole('dialog', { name: 'New row' });
    // Текст - з сіду NAE-src-guard.sql (каталог тестів читає сід), з підставленими параметрами відповіді.
    const message = await within(dialog).findByText(
      'Field «Substance»: node «T-7» is a «REGION» level node; a permit row can only reference an emission source (SRC).',
    );
    // Текст стоїть у клітинці САМЕ цього поля (під списком), а не лише в загальному банері.
    expect(message.closest('[data-pp-field]')?.getAttribute('data-pp-field')).toBe('Substance');
    expect(screen.getByRole('dialog', { name: 'New row' })).toBeTruthy();
    expect(screen.queryByText(Catalog['permits.page.row.added'] ?? '⟦none⟧')).toBeNull();
  });

  it('наявний рядок: форма заповнена, у пакеті лише змінене поле з baseVersion', async () => {
    await openLimits();
    fireEvent.click(screen.getByText('Outfall A'));
    const dialog = await screen.findByRole('dialog', { name: 'Outfall A' });
    expect(within(dialog).getByRole('textbox', { name: /^Annual volume/ })).toHaveProperty('value', '10');

    fireEvent.change(within(dialog).getByRole('textbox', { name: /^Annual volume/ }), { target: { value: '11,5' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(saveBatch).toHaveBeenCalledTimes(1));
    expect(saveBatch).toHaveBeenCalledWith(
      LimitsRegistry,
      [{ clientRowId: 'save', op: 'upsert', id: 11, code: null, baseVersion: 'v11', values: { Annual: '11.5' } }],
      false,
    );
  });

  it('рядок сам із собою не конфліктує за ключем', async () => {
    await openLimits();
    fireEvent.click(screen.getByText('Outfall B'));
    const dialog = await screen.findByRole('dialog', { name: 'Outfall B' });
    fireEvent.change(within(dialog).getByRole('textbox', { name: /^Annual volume/ }), { target: { value: '21' } });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Save' }));
    await waitFor(() => expect(saveBatch).toHaveBeenCalledTimes(1));
    expect(screen.queryByText(/already has a row/)).toBeNull();
  });

  it('видалення: пакет delete з id і токеном', async () => {
    await openLimits();
    fireEvent.click(screen.getByText('Outfall B'));
    const dialog = await screen.findByRole('dialog', { name: 'Outfall B' });
    fireEvent.click(within(dialog).getByRole('button', { name: 'Delete row' }));
    await waitFor(() => expect(saveBatch).toHaveBeenCalledWith(LimitsRegistry, [{ clientRowId: 'delete', op: 'delete', id: 12, code: null, baseVersion: 'v12', values: null }], false));
  });

  it('список «таблиця цього дозволу» бере підписи з рядків сестринської таблиці', async () => {
    await openLimits();
    fireEvent.click(screen.getByText('Outfall A'));
    const dialog = await screen.findByRole('dialog', { name: 'Outfall A' });
    // Поле з'являється зі шторкою, а підпис «Pond 1» — лише коли прийшли рядки сестринської таблиці (getRows): звіряти значення
    // одразу після indByRole — гонка під навантаженням, тож чекаємо саме на значення.
    const place = await within(dialog).findByRole('textbox', { name: /^Place/ });
    await waitFor(() => expect(place).toHaveProperty('value', 'Pond 1'));
    expect(within(dialog).getByText('A table of this permit: Places. Add the row there first.')).toBeTruthy();
    expect(getRows).toHaveBeenCalledWith('PRM_WD_Places', expect.objectContaining({ parentEntryId: 5 }));
    expect(getRows).toHaveBeenCalledWith('Substances', expect.not.objectContaining({ parentEntryId: expect.anything() }));
  });

  it('закінчений дозвіл: рядок відкривається лише для читання', async () => {
    await openLimits(permit({ status: 'Expired' }));
    // U-6 (аудит 2026-11): недоступна, але у фокусі й з причиною (`DisabledReason`), клік шторку не відкриває.
    const add = screen.getByRole('button', { name: 'Add row' });
    expect(add.getAttribute('aria-disabled')).toBe('true');
    fireEvent.click(add);
    expect(screen.queryByRole('dialog', { name: 'New row' })).toBeNull();
    fireEvent.click(screen.getByText('Outfall A'));
    const dialog = await screen.findByRole('dialog', { name: 'Outfall A' });
    expect(within(dialog).queryByRole('button', { name: 'Save' })).toBeNull();
    expect(within(dialog).queryByRole('button', { name: 'Delete row' })).toBeNull();
    expect(within(dialog).getByRole('textbox', { name: /^Annual volume/ })).toHaveProperty('readOnly', true);
  });

  it('глядач без права запису: кнопки таблиці недоступні, у фокусі, з причиною; клік нічого не відкриває', async () => {
    session.permissions = Viewer;
    await openLimits(permit({ status: 'Active' }));
    for (const name of ['Add row', 'Paste from Excel…', 'Import file…']) {
      const button = screen.getByRole('button', { name });
      // U-6 (аудит 2026-11): не нативний `disabled` (поза табуляцією), а `aria-disabled` + опис причини (`DisabledReason`).
      expect(button.getAttribute('aria-disabled')).toBe('true');
      expect((button as HTMLButtonElement).disabled).toBe(false);
      const ids = button.getAttribute('aria-describedby')?.split(' ') ?? [];
      expect(ids.map((id) => document.getElementById(id)?.textContent ?? '').join(' ').trim()).toBe(
        'This permit is read-only here',
      );
      fireEvent.click(button);
      expect(screen.queryByRole('dialog')).toBeNull();
    }
  });

  it('користувач із правом запису: кнопки таблиці без aria-describedby', async () => {
    await openLimits();
    for (const name of ['Add row', 'Paste from Excel…', 'Import file…']) {
      expect(screen.getByRole('button', { name }).hasAttribute('aria-describedby')).toBe(false);
    }
  });
});

describe('вставка з Excel', () => {
  const rowsText = [
    ['Outfall C', '5,5', '1', 'так', '01.03.2026', 'Pond 1', 'Cooling', 'Methane'].join('\t'),
    ['Outfall D', '7', '', '', '', '', '', ''].join('\t'),
  ].join('\n');

  async function openPaste(): Promise<HTMLElement> {
    await openLimits();
    fireEvent.click(screen.getByRole('button', { name: 'Paste from Excel…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Paste rows into Limits' });
    // Пікер (лише таблиця того самого дозволу) і збережене зіставлення читаються асинхронно: поки йдуть, «Check rows» вимкнена.
    await waitFor(() => expect(getRows).toHaveBeenCalledWith(PlacesRegistry, expect.anything()));
    return dialog;
  }

  async function fill(dialog: HTMLElement, text: string): Promise<void> {
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Rows' }), { target: { value: text } });
  }

  it('розбір → перевірка dryRun → запис без dryRun; лише готові рядки', async () => {
    saveBatch.mockImplementation((_code, items, dryRun) =>
      Promise.resolve({
        added: items.length,
        applied: !dryRun,
        deleted: 0,
        dryRun,
        rows: items.map((item) => ({ clientRowId: item.clientRowId, entryId: null, errors: [], status: 'added', version: null })),
        unchanged: 0,
        updated: 0,
      }),
    );
    const dialog = await openPaste();
    await fill(dialog, rowsText);
    expect(await within(dialog).findByText('Rows that can be added to Limits: 2. To be fixed before anything is added: 0.')).toBeTruthy();

    const check = within(dialog).getByRole('button', { name: 'Check rows' });
    await waitFor(() => expect(check).toHaveProperty('disabled', false));
    fireEvent.click(check);
    expect(await within(dialog).findByText('2 rows pass the check, 0 are rejected by the server')).toBeTruthy();
    expect(saveBatch.mock.calls[0]?.[2]).toBe(true);

    fireEvent.click(within(dialog).getByRole('button', { name: 'Add rows: 2' }));
    // Перевірка → (повторна перевірка всіх шматків перед записом) → запис.
    await waitFor(() => expect(saveBatch).toHaveBeenCalledTimes(3));
    expect(saveBatch.mock.calls.map((call) => call[2])).toEqual([true, true, false]);
    const sent = saveBatch.mock.calls[2]?.[1] ?? [];
    expect(sent.map((item) => item.values)).toEqual([
      { PERMIT: '5', Name: 'Outfall C', Annual: '5.5', Count: '1', Active: 'true', Issued: '2026-03-01', Place: '31', Use: '21', Substance: '41' },
      { PERMIT: '5', Name: 'Outfall D', Annual: '7' },
    ]);
    await waitFor(() => expect(screen.queryByRole('dialog', { name: 'Paste rows into Limits' })).toBeNull());
  });

  it('нерозпізнана клітинка названа; «все або нічого»: перевірка й додавання недоступні, нічого не пишеться', async () => {
    const dialog = await openPaste();
    await fill(dialog, ['Outfall C', '12abc'].join('\t') + '\n' + ['Outfall D', '7'].join('\t'));
    expect(await within(dialog).findByText('Rows that can be added to Limits: 1. To be fixed before anything is added: 1.')).toBeTruthy();
    expect(within(dialog).getByText('Row 1, Annual volume: "12abc" is not a number')).toBeTruthy();
    expect(within(dialog).getByText('Nothing is added while there are problems. Fix them and check the rows again.')).toBeTruthy();
    expect(within(dialog).getByRole('button', { name: 'Check rows' })).toHaveProperty('disabled', true);
    expect(within(dialog).getByRole('button', { name: 'Add rows: 0' })).toHaveProperty('disabled', true);
    expect(saveBatch).not.toHaveBeenCalled();
  });

  it('понад 5000 рядків: причина названа, «Check rows» і «Add» недоступні, нічого не пишеться', async () => {
    const dialog = await openPaste();
    await fill(dialog, Array.from({ length: 5001 }, (_, index) => `N${String(index)}\t1`).join('\n'));
    expect(await within(dialog).findByText('More than 5000 rows: nothing is added. Split the data into several parts.')).toBeTruthy();
    expect(within(dialog).getByRole('button', { name: 'Check rows' })).toHaveProperty('disabled', true);
    expect(within(dialog).getByRole('button', { name: 'Add rows: 0' })).toHaveProperty('disabled', true);
    expect(saveBatch).not.toHaveBeenCalled();
  });

  it('CSV більший за 5 МБ не читається: повідомлення біля поля, текст порожній', async () => {
    const dialog = await openPaste();
    const big = new File(['Name;Annual\nA;1\n'], 'big.csv', { type: 'text/csv' });
    Object.defineProperty(big, 'size', { value: 5 * 1024 * 1024 + 1 });
    const input = dialog.querySelector('input[type="file"]');
    await userEvent.setup({ applyAccept: false }).upload(input as HTMLInputElement, big);
    expect(await within(dialog).findByText('The file is larger than 5 MB, so nothing was loaded. Split it into several files.')).toBeTruthy();
    expect(within(dialog).getByRole('textbox', { name: 'Rows' })).toHaveProperty('value', '');
    expect(within(dialog).getByText('Nothing to add yet')).toBeTruthy();
  });

  it('відмова середнього шматка під час запису: банер «зупинено», шматок до нього лишається записаним', async () => {
    saveBatch.mockImplementation((_code, items, dryRun) => {
      const second = items[0]?.clientRowId === 'row-501';
      const refused = !dryRun && second;
      return Promise.resolve({
        added: 0,
        applied: !dryRun && !refused,
        deleted: 0,
        dryRun,
        rows: items.map((item) => ({
          clientRowId: item.clientRowId,
          entryId: null,
          errors: refused ? [{ errorCode: 'ECR-REG-4221', field: 'Name', messageKey: 'permits.page.row.required', params: {} }] : [],
          status: 'added',
          version: null,
        })),
        unchanged: 0,
        updated: 0,
      });
    });
    const dialog = await openPaste();
    await fill(dialog, Array.from({ length: 501 }, (_, index) => `N${String(index)}\t1`).join('\n'));
    const check = within(dialog).getByRole('button', { name: 'Check rows' });
    await waitFor(() => expect(check).toHaveProperty('disabled', false));
    fireEvent.click(check);
    fireEvent.click(await within(dialog).findByRole('button', { name: 'Add rows: 501' }));
    expect(await within(dialog).findByText('Stopped after saving 500 rows')).toBeTruthy();
    expect(saveBatch.mock.calls.map((call) => call[2])).toEqual([true, true, true, true, false, false]);
  });

  it('відхилений сервером рядок блокує весь запис: Add недоступна, не записано нічого', async () => {
    saveBatch.mockImplementation((_code, items, dryRun) =>
      Promise.resolve({
        added: 0,
        applied: !dryRun,
        deleted: 0,
        dryRun,
        rows: items.map((item, index) => ({
          clientRowId: item.clientRowId,
          entryId: null,
          errors: dryRun && index === 0 ? [{ errorCode: 'ECR-REG-4221', field: 'Name', messageKey: 'permits.page.row.required', params: {} }] : [],
          status: 'added',
          version: null,
        })),
        unchanged: 0,
        updated: 0,
      }),
    );
    const dialog = await openPaste();
    await fill(dialog, ['A', '1'].join('\t') + '\n' + ['B', '2'].join('\t'));
    const check = within(dialog).getByRole('button', { name: 'Check rows' });
    await waitFor(() => expect(check).toHaveProperty('disabled', false));
    fireEvent.click(check);
    expect(await within(dialog).findByText('0 rows pass the check, 1 is rejected by the server')).toBeTruthy();
    expect(within(dialog).getByText('Row 1: Required')).toBeTruthy();
    expect(within(dialog).getByText('Nothing is added while there are problems. Fix them and check the rows again.')).toBeTruthy();

    expect(within(dialog).getByRole('button', { name: 'Add rows: 0' })).toHaveProperty('disabled', true);
    expect(saveBatch.mock.calls.every((call) => call[2] === true)).toBe(true);
  });

  it('CSV-файл: крапка з комою, заголовок пропущено', async () => {
    const dialog = await openPaste();
    const file = new File(['Name;Annual\nOutfall C;5,5\n'], 'rows.csv', { type: 'text/csv' });
    const input = dialog.querySelector('input[type="file"]');
    expect(input).not.toBeNull();
    await userEvent.setup().upload(input as HTMLInputElement, file);
    expect(await within(dialog).findByText('Rows that can be added to Limits: 1. To be fixed before anything is added: 0.')).toBeTruthy();
    expect(within(dialog).getByRole('checkbox', { name: 'The first line is a header (skip it)' })).toHaveProperty('checked', true);
  });

  it('порожній ввід: нічого додавати', async () => {
    const dialog = await openPaste();
    expect(within(dialog).getByText('Nothing to add yet')).toBeTruthy();
    expect(within(dialog).getByRole('button', { name: 'Check rows' })).toHaveProperty('disabled', true);
  });
});

describe('вставка: зіставлення стовпців і значення за кодом чи назвою (людина 06.11)', () => {
  /** Сервер `entries/batch`: перевірка й запис проходять. */
  function batchOk(): void {
    saveBatch.mockImplementation((_code, items, dryRun) =>
      Promise.resolve({
        added: items.length,
        applied: !dryRun,
        deleted: 0,
        dryRun,
        rows: items.map((item) => ({ clientRowId: item.clientRowId, entryId: null, errors: [], status: 'added', version: null })),
        unchanged: 0,
        updated: 0,
      }),
    );
  }

  async function openPaste(): Promise<HTMLElement> {
    await openLimits();
    fireEvent.click(screen.getByRole('button', { name: 'Paste from Excel…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Paste rows into Limits' });
    await waitFor(() => expect(getRows).toHaveBeenCalledWith(PlacesRegistry, expect.anything()));
    return dialog;
  }

  const select = (dialog: HTMLElement, column: string): HTMLInputElement =>
    within(dialog).getByRole('textbox', { name: `Table column for «${column}»` }) as HTMLInputElement;

  // ✎ fx-native-selects-rest: стовпець таблиці — `Select` Mantine; поле показує ПІДПИС стовпця (обов'язковий — із « *»).
  const ColumnLabels: Record<string, string> = { Substance: 'Substance', Name: 'Name', Annual: 'Annual volume', Use: 'Type of use' };
  const shown = (dialog: HTMLElement, column: string): string => select(dialog, column).value;
  const mapsTo = (dialog: HTMLElement, column: string, code: string): void => {
    expect(shown(dialog, column).replace(/ \*$/, '')).toBe(ColumnLabels[code]);
  };
  const mapTo = async (dialog: HTMLElement, column: string, code: string): Promise<void> => {
    fireEvent.click(select(dialog, column));
    const option = (await screen.findAllByRole('option')).find((item) => (item.textContent ?? '').replace(/ \*$/, '') === ColumnLabels[code]);
    if (option === undefined) throw new Error(`немає варіанта ${code}`);
    fireEvent.click(option);
  };

  async function addAll(dialog: HTMLElement, rows: number): Promise<void> {
    const check = within(dialog).getByRole('button', { name: 'Check rows' });
    await waitFor(() => expect(check).toHaveProperty('disabled', false));
    fireEvent.click(check);
    fireEvent.click(await within(dialog).findByRole('button', { name: `Add rows: ${String(rows)}` }));
    await waitFor(() => expect(screen.queryByRole('dialog', { name: 'Paste rows into Limits' })).toBeNull());
  }

  it('переставлені стовпці з заголовком: автозіставлення за назвою/кодом, посилання за кодом і за назвою', async () => {
    batchOk();
    const dialog = await openPaste();
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Rows' }), {
      target: { value: ['Substance\tName\tannual volume\tTYPE OF USE', 'ch4\tOutfall C\t5,5\tprocess', 'Benzene\tOutfall D\t7\tCOOL'].join('\n') },
    });

    // Заголовок упізнано сам; кожен стовпець файлу зіставлено зі своїм стовпцем таблиці.
    expect(within(dialog).getByRole('checkbox', { name: 'The first line is a header (skip it)' })).toHaveProperty('checked', true);
    mapsTo(dialog, 'Substance', 'Substance');
    mapsTo(dialog, 'Name', 'Name');
    mapsTo(dialog, 'annual volume', 'Annual');
    mapsTo(dialog, 'TYPE OF USE', 'Use');
    expect(await within(dialog).findByText('Rows that can be added to Limits: 2. To be fixed before anything is added: 0.')).toBeTruthy();

    await addAll(dialog, 2);
    const sent = saveBatch.mock.calls.at(-1)?.[1] ?? [];
    expect(sent.map((item) => item.values)).toEqual([
      { PERMIT: '5', Name: 'Outfall C', Annual: '5.5', Use: '22', Substance: '41' },
      { PERMIT: '5', Name: 'Outfall D', Annual: '7', Use: '21', Substance: '42' },
    ]);
    // Сервер отримав РІЗНІ значення кожного стовпця-посилання (таблиця того самого дозволу - не його справа).
    expect(importServer.lookups.at(-1)).toEqual({
      columns: [
        { column: 'Use', values: ['COOL', 'process'] },
        { column: 'Substance', values: ['Benzene', 'ch4'] },
      ],
      derive: true,
    });
  });

  it('збережене зіставлення таблиці застосовується до заголовків, яких автозіставлення не знає', async () => {
    batchOk();
    importServer.mapping = { ...importServer.mapping, columns: { stoff: 'Substance', bezeichnung: 'Name', jahresmenge: 'Annual' }, rowVersion: 'rv-saved' };
    const dialog = await openPaste();
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Rows' }), {
      target: { value: ['Stoff\tBezeichnung\tJahres-menge', 'Methane\tOutfall C\t3'].join('\n') },
    });
    mapsTo(dialog, 'Stoff', 'Substance');
    mapsTo(dialog, 'Bezeichnung', 'Name');
    mapsTo(dialog, 'Jahres-menge', 'Annual');
    await addAll(dialog, 1);
    expect(saveBatch.mock.calls.at(-1)?.[1].map((item) => item.values)).toEqual([{ PERMIT: '5', Name: 'Outfall C', Annual: '3', Substance: '41' }]);
    // Зіставлення не змінилось - нічого не зберігається.
    expect(importServer.saves).toEqual([]);
  });

  it('змінене зіставлення зберігається для таблиці з If-Match (право Permit.EditType)', async () => {
    batchOk();
    session.permissions = [...Editor, 'Permit.EditType'];
    importServer.mapping = { ...importServer.mapping, columns: { stoff: 'Substance' }, rowVersion: 'rv-saved' };
    const dialog = await openPaste();
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Rows' }), {
      target: { value: ['Stoff\tName\tMenge', 'Methane\tOutfall C\t3'].join('\n') },
    });
    // «Menge» не впізнано: Annual (обов'язковий) не зіставлено - запис заблоковано.
    expect(shown(dialog, 'Menge')).toBe('— do not import —');
    expect(within(dialog).getByText('Required columns are not matched: Annual volume')).toBeTruthy();
    expect(within(dialog).getByRole('button', { name: 'Check rows' })).toHaveProperty('disabled', true);

    await mapTo(dialog, 'Menge', 'Annual');
    expect(within(dialog).queryByText('Required columns are not matched: Annual volume')).toBeNull();
    expect(within(dialog).getByRole('checkbox', { name: 'Remember this mapping for Limits (for everyone)' })).toHaveProperty('checked', true);
    await addAll(dialog, 1);
    expect(importServer.saves).toEqual([{ columns: { stoff: 'Substance', name: 'Name', menge: 'Annual' }, ifMatch: '"rv-saved"' }]);
  });

  it('стовпець зіставлено двічі - запис заблоковано', async () => {
    const dialog = await openPaste();
    fireEvent.change(within(dialog).getByRole('textbox', { name: 'Rows' }), { target: { value: ['Name\tAnnual\tX', 'A\t1\tB'].join('\n') } });
    await mapTo(dialog, 'X', 'Name');
    expect(within(dialog).getByText('A column is matched to several file columns: Name')).toBeTruthy();
    expect(within(dialog).getByRole('button', { name: 'Check rows' })).toHaveProperty('disabled', true);
  });

  it("нерозв'язані значення - перелік РІЗНИХ значень із кількістю рядків і причиною; виправлення відкриває перевірку", async () => {
    batchOk();
    const dialog = await openPaste();
    const rows = within(dialog).getByRole('textbox', { name: 'Rows' });
    fireEvent.change(rows, {
      target: { value: ['Name\tAnnual\tSubstance', 'A\t1\tXylene', 'B\t2\txylene', 'C\t3\tNope', 'D\t4\tMethane'].join('\n') },
    });
    const list = await within(dialog).findByRole('list', { name: 'Values that could not be matched' });
    // «Xylene» і «xylene» - одне значення (регістр не важить), два рядки; порядок - як у файлі.
    expect(within(list).getAllByRole('listitem').map((item) => item.textContent)).toEqual([
      'Substance: «Xylene» — several entries have this name — use the code (rows: 2)',
      'Substance: «Nope» — no entry has this code or name (rows: 1)',
    ]);
    expect(within(dialog).getByText('Nothing is added while there are problems. Fix them and check the rows again.')).toBeTruthy();
    expect(within(dialog).getByRole('button', { name: 'Check rows' })).toHaveProperty('disabled', true);
    expect(saveBatch).not.toHaveBeenCalled();

    // Код замість неоднозначної назви, без невідомого рядка.
    fireEvent.change(rows, { target: { value: ['Name\tAnnual\tSubstance', 'A\t1\tX1', 'B\t2\tX2', 'D\t4\tMethane'].join('\n') } });
    expect(await within(dialog).findByText('Rows that can be added to Limits: 3. To be fixed before anything is added: 0.')).toBeTruthy();
    await addAll(dialog, 3);
    expect(saveBatch.mock.calls.at(-1)?.[1].map((item) => item.values?.['Substance'])).toEqual(['43', '44', '41']);
  });

  it('Import file… з .xlsx: аркуш читає сервер, людина обирає інший аркуш', async () => {
    batchOk();
    importServer.workbook = {
      Notes: [['Read me']],
      Sources: [
        ['Annual volume', 'Name'],
        ['8', 'Outfall X'],
      ],
    };
    await openLimits();
    fireEvent.click(screen.getByRole('button', { name: 'Import file…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Paste rows into Limits' });
    const input = dialog.querySelector('input[type="file"]');
    const book = new File(['PK'], 'rows.xlsx', { type: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet' });
    await userEvent.setup().upload(input as HTMLInputElement, book);

    const sheet = (await within(dialog).findByRole('textbox', { name: 'Sheet' })) as HTMLInputElement;
    expect(sheet.value).toBe('Notes');
    fireEvent.click(sheet);
    fireEvent.click(await screen.findByRole('option', { name: 'Sources' }));
    await waitFor(() => expect(importServer.sheetsRead).toEqual([null, 'Sources']));
    expect(await within(dialog).findByText('Rows that can be added to Limits: 1. To be fixed before anything is added: 0.')).toBeTruthy();
    mapsTo(dialog, 'Annual volume', 'Annual');
    await addAll(dialog, 1);
    expect(saveBatch.mock.calls.at(-1)?.[1].map((item) => item.values)).toEqual([{ PERMIT: '5', Name: 'Outfall X', Annual: '8' }]);
  });
});

describe('стани завантаження', () => {
  it('404 дозволу — повідомлення про відмову, а не порожній екран', async () => {
    getPermit.mockRejectedValue(new EcrApiError({ status: 404, title: 'Not found', errorCode: 'ECR-PRM-0404', detail: 'x' } as never));
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <TestProviders>
        <QueryClientProvider client={client}>
          <MemoryRouter initialEntries={['/admin/permits/77']}>
            <Routes>
              <Route path="/admin/permits/:id" element={<PermitPage />} />
            </Routes>
          </MemoryRouter>
        </QueryClientProvider>
      </TestProviders>,
    );
    expect(await screen.findByRole('link', { name: '← Back to Permits' })).toBeTruthy();
    expect(screen.queryByRole('tablist')).toBeNull();
  });

  it.each(['abc', '0', '-3', '1.5', '12abc'])('/admin/permits/%s — «не знайдено», запиту до API немає', async (bad) => {
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    render(
      <TestProviders>
        <QueryClientProvider client={client}>
          <MemoryRouter initialEntries={[`/admin/permits/${bad}`]}>
            <Routes>
              <Route path="/admin/permits/:id" element={<PermitPage />} />
            </Routes>
          </MemoryRouter>
        </QueryClientProvider>
      </TestProviders>,
    );
    expect(await screen.findByText('Page not found')).toBeTruthy();
    expect(getPermit).not.toHaveBeenCalled();
    expect(screen.queryByRole('tablist')).toBeNull();
  });
});

