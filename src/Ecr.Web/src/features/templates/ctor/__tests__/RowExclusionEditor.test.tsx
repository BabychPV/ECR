import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { renderWithQuery } from '@/test/render';
import { EcrApiError } from '@/api/client';
import { RowExclusionEditor } from '@/features/templates/ctor/RowExclusionEditor';
import type { TemplateTable } from '@/features/templates/ctor/ctorModel';

const apiFetch = vi.fn();
vi.mock('@/api/client', async (original) => ({
  ...(await original<typeof import('@/api/client')>()),
  apiFetch: (...args: unknown[]) => apiFetch(...args),
}));

/**
 * ✎ R3 row-active-condition F2 (AC-1): «Rows excluded when» у конструкторі — колонки лише Lookup, збереження шле
 * `PUT …/sheets/{s}/tables/{c}/row-exclusion` з колонкою, значеннями «рахується» і прапорцями; опублікована версія — без
 * кнопок (зміна новою версією).
 * Мутація: у `RowExclusionEditor` прибрати `statusRequired` з тіла — червоніє перевірка тіла.
 */
function table(rule: TemplateTable['rowExclusion'] = null): TemplateTable {
  return {
    id: 3,
    code: 'T6_11',
    columns: [
      { id: 10, code: 'Land_Status', dataType: 'Lookup', lookupRegistryDefId: 5, headerL10n: { values: { en: 'Status' } } },
      { id: 11, code: 'Volume', dataType: 'Decimal', lookupRegistryDefId: null, headerL10n: { values: { en: 'Volume' } } },
    ],
    rows: [],
    rowExclusion: rule,
  } as unknown as TemplateTable;
}

describe('RowExclusionEditor', () => {
  afterEach(() => apiFetch.mockReset());

  it('зберігає правило таблиці з колонкою статусу, значеннями й «статус обовʼязковий»', async () => {
    apiFetch.mockImplementation((url: string) => {
      if (url === '/api/v1/registries') return Promise.resolve([{ id: 5, code: 'EQUIPSTATUS' }]);
      if (url.startsWith('/api/v1/registries/EQUIPSTATUS/entries?asOf=')) return Promise.resolve([{ id: 1, code: 'RUNNING', display: 'Running' }, { id: 2, code: 'INACTIVE', display: 'Inactive' }]);
      return Promise.resolve({ rowExclusion: null });
    });
    renderWithQuery(
      <RowExclusionEditor
        templateVersionId={25}
        sheetCode="S06"
        table={table({ statusColumnCode: 'Land_Status', statusColumnDefId: 10, countedEntryIds: [1], emptyIsExcluded: true, statusRequired: false })}
        canEdit
      />,
    );

    fireEvent.click(screen.getByLabelText(/Status is required|rowExclusion\.statusRequired/));
    fireEvent.click(screen.getByRole('button', { name: /Save rule|rowExclusion\.save/ }));

    await waitFor(() => expect(apiFetch).toHaveBeenCalledWith(
      '/api/v1/template-versions/25/sheets/S06/tables/T6_11/row-exclusion',
      expect.objectContaining({ method: 'PUT' }),
    ));
    const call = apiFetch.mock.calls.find(([url]) => String(url).endsWith('/row-exclusion'));
    expect(JSON.parse(String((call?.[1] as { body: string }).body))).toEqual({
      statusColumnCode: 'Land_Status',
      countedEntryIds: [1],
      emptyIsExcluded: true,
      statusRequired: true,
    });
  });

  it('a refused save is shown to the user in the editor (meta.handled does not swallow it)', async () => {
    apiFetch.mockImplementation((url: string) =>
      url.endsWith('/row-exclusion')
        ? Promise.reject(new EcrApiError({ status: 409, title: 'Conflict', detail: 'Rule refused', errorCode: 'ECR-TMPL-0409', correlationId: 'c-1' }))
        : Promise.resolve([]));
    renderWithQuery(
      <RowExclusionEditor
        templateVersionId={25}
        sheetCode="S06"
        table={table({ statusColumnCode: 'Land_Status', statusColumnDefId: 10, countedEntryIds: [1], emptyIsExcluded: true, statusRequired: false })}
        canEdit
      />,
    );

    fireEvent.click(screen.getByRole('button', { name: /Remove rule|rowExclusion\.remove/ }));

    const alert = await screen.findByRole('alert');
    expect(alert.textContent).toContain('ECR-TMPL-0409');
  });

  it('опублікована версія: правило видно, кнопок збереження немає', () => {
    apiFetch.mockResolvedValue([]);
    renderWithQuery(
      <RowExclusionEditor
        templateVersionId={24}
        sheetCode="S06"
        table={table({ statusColumnCode: 'Land_Status', statusColumnDefId: 10, countedEntryIds: [1], emptyIsExcluded: true, statusRequired: false })}
        canEdit={false}
      />,
    );

    expect(screen.queryByRole('button', { name: /Save rule|rowExclusion\.save/ })).toBeNull();
    expect(screen.getByText(/Published version|rowExclusion\.readOnly/)).toBeTruthy();
  });
});
