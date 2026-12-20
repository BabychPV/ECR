import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { TestProviders } from '@/test/render';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { apiFetch } from '@/api/client';
import { EmptySourcePick, pickMissing, pickRef, SourceTablePicker, type SourcePick } from '../SourceTablePicker';

vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, unknown>) =>
    (Catalog[key] ?? `⟦${key}⟧`).replace(/\{(\w+)\}/g, (_, name: string) => String(params?.[name] ?? `{${name}}`)),
}));

const Subjects = [
  { code: 'FLARE300', name: 'Flares 300', isActive: true, permitTypeCode: 'AIR', methodologyId: 7, methodologyCode: 'FLR' },
  { code: 'OLD', name: 'Old stream', isActive: false, permitTypeCode: null, methodologyId: 7, methodologyCode: 'FLR' },
];

vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: vi.fn((url: string) => Promise.resolve(url.endsWith('/calc-subjects') ? Subjects : { items: [] })),
}));

afterEach(cleanup);

function renderPicker(value: SourcePick, onChange: (next: SourcePick) => void): void {
  render(
    <TestProviders>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <SourceTablePicker value={value} onChange={onChange} />
      </QueryClientProvider>
    </TestProviders>,
  );
}

describe('SourceTablePicker', () => {
  // Found on the stand: choosing «fact by permit» silently left «Table rows» — the handler knew only two forms.
  it.each([
    ['Rows by month', 'MonthRows'],
    ['Fact by permit (a row per cell and permit)', 'PermitFact'],
  ])('форма рядків «%s» доходить до опису джерела', async (label, shape) => {
    const user = userEvent.setup();
    const onChange = vi.fn();
    renderPicker(EmptySourcePick, onChange);

    await user.click(screen.getByRole('textbox', { name: 'Row shape' }));
    await user.click(await screen.findByRole('option', { name: label }));

    expect(onChange).toHaveBeenCalledWith({ ...EmptySourcePick, shape });
  });

  // integ-calc-pi-3 AC-5: «External calculation» chooses a calculation flow instead of a template table.
  it('«External calculation» скидає вибір таблиці шаблону', async () => {
    const user = userEvent.setup();
    const onChange = vi.fn();
    renderPicker({ templateCode: 'Land', sheetCode: 'S', tableCode: 'T', shape: 'Wide' }, onChange);

    await user.click(screen.getByRole('textbox', { name: 'Row shape' }));
    await user.click(await screen.findByRole('option', { name: 'External calculation' }));

    expect(onChange).toHaveBeenCalledWith({ ...EmptySourcePick, shape: 'CalcSubject' });
  });

  it('перелік потоків: код і назва, вимкнений позначено; вибір несе тип дозволу потоку', async () => {
    const user = userEvent.setup();
    const onChange = vi.fn();
    renderPicker({ ...EmptySourcePick, shape: 'CalcSubject' }, onChange);

    expect(screen.queryByRole('textbox', { name: 'Template' })).toBeNull();
    await user.click(screen.getByRole('textbox', { name: 'Calculation stream' }));
    expect(await screen.findByRole('option', { name: 'Old stream (OLD) (switched off)' })).toBeTruthy();
    await user.click(await screen.findByRole('option', { name: 'Flares 300 (FLARE300)' }));

    expect(onChange).toHaveBeenCalledWith({ ...EmptySourcePick, shape: 'CalcSubject', calcSubjectCode: 'FLARE300', calcPermitType: 'AIR' });
    expect(vi.mocked(apiFetch)).toHaveBeenCalledWith('/api/v1/report-datasets/calc-subjects');
  });

  it('посилання й «ще потрібно» для потоку — лише код потоку', () => {
    const calc: SourcePick = { ...EmptySourcePick, shape: 'CalcSubject' };

    expect(pickRef(calc)).toBeNull();
    expect(pickMissing(calc)).toEqual(['Calculation stream']);
    expect(pickRef({ ...calc, calcSubjectCode: 'FLARE300' })).toEqual({
      templateCode: '',
      sheetCode: '',
      tableCode: '',
      shape: 'CalcSubject',
      calcSubjectCode: 'FLARE300',
    });
    // ✎ integ-calc-pi-4: a flow without `calcPermitType` (the list has not arrived yet) — the choice is incomplete, otherwise the dataset would be created without the permit header.
    expect(pickMissing({ ...calc, calcSubjectCode: 'FLARE300' })).toEqual(['Calculation stream']);
    expect(pickMissing({ ...calc, calcSubjectCode: 'FLARE300', calcPermitType: null })).toEqual([]);
    expect(pickMissing(EmptySourcePick)).toEqual(['Template', 'Sheet', 'Table']);
  });
});
