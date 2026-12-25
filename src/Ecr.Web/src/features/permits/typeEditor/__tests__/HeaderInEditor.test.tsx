import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { apiFetch } from '@/api/client';
import { PermitTypeEditorPage } from '@/pages/admin/PermitTypeEditorPage';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { TestProviders } from '@/test/render';
import * as typesApi from '../../api/typesApi';
import type { PermitType, PermitTypeColumn } from '../../api/types';
import { AutosaveDelayMs } from '../useTypeEditor';
import { column, headerRoles, permitType } from './fixtures';

/**
 * The permit header in the type editor page: what the person changes reaches `PUT`, a published field is refused with the
 * number of permits that hold its value, and a moved or a missing role is said in the publish dialog.
 *
 * Mutations: drop `headerFields` from `bodyOf` - "adds a flag" is red; `publishedUse` always `undefined` - the refusals are red.
 */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) =>
    (Catalog[key] ?? `⟦${key}⟧`).replace(/\{(\w+)\}/g, (match, name: string) =>
      params !== undefined && name in params ? String(params[name]) : match,
    ),
}));
vi.mock('@/api/client', async (importOriginal) => ({ ...(await importOriginal<typeof import('@/api/client')>()), apiFetch: vi.fn() }));
vi.mock('@/features/permits/api/typesApi', () => ({
  getPermitType: vi.fn(),
  replacePermitType: vi.fn(),
  publishPermitType: vi.fn(),
  openPermitTypeVersion: vi.fn(),
  deletePermitType: vi.fn(),
  getPermitTypeUsage: vi.fn(),
}));
vi.mock('@/shared/session/useSession', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/session/useSession')>()),
  useSession: () => ({ data: { permissions: ['Permit.EditType', 'Permit.PublishType'], isSimulation: false } }),
}));

const put = vi.mocked(typesApi.replacePermitType);

const fields: PermitTypeColumn[] = [
  column('Ref_No', { key: true, required: true, nameL10n: { en: 'Reference number' }, systemRole: 'permit.number' }),
  column('Closed', { dataType: 'Date', nameL10n: { en: 'Closed on' }, systemRole: 'permit.actualEnd' }),
  column('Extended', { dataType: 'Date', nameL10n: { en: 'Extended until' } }),
];

/** Version 2 of a published type is being edited; 42 permits, 9 of them have an end date. */
function publishedType(over: Partial<PermitType> = {}): PermitType {
  return permitType({
    status: 'Published',
    version: 1,
    draftVersion: 2,
    headerFields: fields,
    headerRoles: headerRoles.map((role) => ({
      ...role,
      publishedField: fields.find((field) => field.systemRole === role.code)?.code ?? null,
    })),
    ...over,
  });
}

beforeEach(() => {
  vi.mocked(apiFetch).mockImplementation(() => Promise.resolve([]) as never);
  vi.mocked(typesApi.getPermitTypeUsage).mockResolvedValue({
    instanceCount: 42,
    tables: [],
    usedInDocumentCount: 0,
    headerFields: [{ code: 'Ref_No', valueCount: 42 }, { code: 'Closed', valueCount: 9 }, { code: 'Extended', valueCount: 0 }],
  });
  put.mockImplementation((_code, body) => Promise.resolve(publishedType({ headerFields: body.headerFields ?? [], rowVersion: 'rv-2' })));
});
afterEach(() => {
  cleanup();
  vi.clearAllMocks();
});

async function open(query: string, type = publishedType()): Promise<void> {
  vi.mocked(typesApi.getPermitType).mockResolvedValue(type);
  render(
    <TestProviders>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter initialEntries={[`/admin/permits/types/WaterDischarge?t=__head${query}`]}>
          <Routes>
            <Route path="/admin/permits/types/:code" element={<PermitTypeEditorPage />} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </TestProviders>,
  );
  await screen.findByRole('region', { name: 'What the system uses' });
  await waitFor(() => expect(typesApi.getPermitTypeUsage).toHaveBeenCalled());
}

/** What a screen reader adds to the Type selector. */
const typeDescription = (inspector: HTMLElement): string =>
  (within(inspector).getByLabelText('Type', { selector: 'input' }).getAttribute('aria-describedby') ?? '')
    .split(' ')
    .map((id) => document.getElementById(id)?.textContent ?? '')
    .join('');

const saved = async (): Promise<PermitTypeColumn[]> => {
  await waitFor(() => expect(put).toHaveBeenCalled(), { timeout: AutosaveDelayMs + 3000 });
  return put.mock.calls.at(-1)![1].headerFields ?? [];
};

describe('permit header in the type editor', () => {
  it('adds a flag: the code comes from the name, and the whole header is saved', async () => {
    await open('');
    fireEvent.click(screen.getByRole('button', { name: 'Add flag' }));
    const dialog = await screen.findByRole('dialog', { name: 'Add a flag' });
    await waitFor(() => expect(within(dialog).getByText('It is empty in the 42 existing permits.')).toBeTruthy());
    fireEvent.change(within(dialog).getByLabelText('Name (English)'), { target: { value: 'Goes to report C' } });
    expect((within(dialog).getByLabelText('Code') as HTMLInputElement).value).toBe('Goes_to_report_C');
    fireEvent.click(within(dialog).getByRole('button', { name: 'Add flag' }));

    const next = await saved();
    expect(next.map((field) => [field.code, field.dataType, field.systemRole ?? null])).toEqual([
      ['Ref_No', 'String', 'permit.number'],
      ['Closed', 'Date', 'permit.actualEnd'],
      ['Extended', 'Date', null],
      ['Goes_to_report_C', 'Bool', null],
    ]);
  }, 15_000);

  it('a code that exists already is named and nothing is added', async () => {
    await open('');
    fireEvent.click(screen.getByRole('button', { name: 'Add field' }));
    const dialog = await screen.findByRole('dialog', { name: 'Add a field' });
    fireEvent.change(within(dialog).getByLabelText('Name (English)'), { target: { value: 'Another' } });
    fireEvent.change(within(dialog).getByLabelText('Code'), { target: { value: 'closed' } });
    expect(within(dialog).getByText(/The permit field "closed" is listed twice/)).toBeTruthy();
    fireEvent.click(within(dialog).getByRole('button', { name: 'Add field' }));
    expect(screen.getByRole('dialog', { name: 'Add a field' })).toBeTruthy();
    expect(screen.queryByText('Another')).toBeNull();
  });

  it('a published field is not removed: the number of permits with a value, and nothing is saved', async () => {
    await open('&panel=Closed');
    const inspector = await screen.findByTestId('header-field-inspector');
    await waitFor(() => expect(screen.queryByText('New')).toBeNull());
    fireEvent.click(within(inspector).getByRole('button', { name: 'Remove field…' }));
    const dialog = await screen.findByRole('dialog', { name: 'Remove “Closed on”?' });
    expect(await within(dialog).findByText('“Closed on” can’t be removed: 9 of 42 permits have a value in it.')).toBeTruthy();
    fireEvent.click(within(dialog).getByRole('button', { name: 'Close' }));
    expect(put).not.toHaveBeenCalled();
  });

  it('under the type stands how many permits have a value; going from field to field asks the server once', async () => {
    await open('&panel=Closed');
    const inspector = await screen.findByTestId('header-field-inspector');
    await waitFor(() => expect(typeDescription(inspector)).toBe('9 of 42 permits have a value.'));
    fireEvent.click(screen.getByText('Extended until'));
    expect(await within(inspector).findByText('0 of 42 permits have a value.')).toBeTruthy();
    fireEvent.click(screen.getByText('Reference number'));
    expect(await within(inspector).findByText('All 42 permits have a value.')).toBeTruthy();
    expect(typesApi.getPermitTypeUsage).toHaveBeenCalledTimes(1);
  });

  it('no line under the type when the server does not give the numbers', async () => {
    vi.mocked(typesApi.getPermitTypeUsage).mockRejectedValue(new Error('refused'));
    await open('&panel=Closed');
    const inspector = await screen.findByTestId('header-field-inspector');
    await waitFor(() => expect(vi.mocked(typesApi.getPermitTypeUsage).mock.settledResults[0]?.type).toBe('rejected'));
    expect(typeDescription(inspector)).toBe('');
    expect(within(inspector).queryByText(/have a value|has a value|No values yet/)).toBeNull();
  });

  it('a field that is only in the draft is removed after the question', async () => {
    await open('&panel=Fresh', publishedType({ headerFields: [...fields, column('Fresh', { nameL10n: { en: 'Fresh one' } })] }));
    expect(await screen.findByText('New')).toBeTruthy();
    fireEvent.click(within(await screen.findByTestId('header-field-inspector')).getByRole('button', { name: 'Remove field…' }));
    fireEvent.click(within(await screen.findByRole('dialog', { name: /Fresh one/ })).getByRole('button', { name: 'Remove field' }));
    expect((await saved()).map((field) => field.code)).toEqual(['Ref_No', 'Closed', 'Extended']);
  }, 15_000);

  it('publishing with a moved role says what changes, that the validity stays and that reports follow the date', async () => {
    const moved = fields.map((field) =>
      field.code === 'Closed' ? { ...field, systemRole: null } : field.code === 'Extended' ? { ...field, systemRole: 'permit.actualEnd' } : field,
    );
    await open('&dialog=publish-type', publishedType({ headerFields: moved }));
    const dialog = await screen.findByRole('dialog', { name: /^Publish/ });
    expect(within(dialog).getByText('Role “Actual end date” moves from “Closed on” to “Extended until”.')).toBeTruthy();
    expect(await within(dialog).findByText(/take the actual end date of all 42 permits from the new field/)).toBeTruthy();
    expect(within(dialog).getByText(/^The validity period of the permits doesn’t change, but reports decide by this date/)).toBeTruthy();
    expect(within(dialog).getByRole('button', { name: 'Publish' })).toBeTruthy();
  });

  it('nothing to publish while a required role is empty', async () => {
    await open('&dialog=publish-type', publishedType({ headerFields: fields.map((field) => (field.code === 'Closed' ? { ...field, systemRole: null } : field)) }));
    const dialog = await screen.findByRole('dialog', { name: /^Publish/ });
    expect(within(dialog).getByText('This version can’t be published')).toBeTruthy();
    expect(within(dialog).getByText('No field has the role “Actual end date”. It is required.')).toBeTruthy();
    expect(within(dialog).queryByRole('button', { name: 'Publish' })).toBeNull();
  });

  it('a required field without a role is published: the permit form fills it', async () => {
    await open('&dialog=publish-type', publishedType({ headerFields: fields.map((field) => (field.code === 'Extended' ? { ...field, required: true } : field)) }));
    const dialog = await screen.findByRole('dialog', { name: /^Publish/ });
    expect(within(dialog).queryByText('This version can’t be published')).toBeNull();
    expect(within(dialog).getByRole('button', { name: 'Publish' })).toBeTruthy();
  });
});
