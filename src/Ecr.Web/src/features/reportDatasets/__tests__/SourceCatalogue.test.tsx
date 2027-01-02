import { useState, type JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { TestProviders } from '@/test/render';
import { catalogText } from '@/test/__tests__/a11yFixtures';
import { EmptySourcePick, pickSource, SourceTablePicker, type SourcePick } from '../SourceTablePicker';

/** F448, the picture B the owner chose: on the left everything the system has. All codes are made up here: none is known to the program. */
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) => catalogText(key, params),
}));

const name = (en: string): { values: { en: string } } => ({ values: { en } });
const answers: readonly (readonly [RegExp, unknown])[] = [
  [/\/templates\/\d+\/versions/, { items: [{ id: 51, status: 'Published' }], total: 1 }],
  [/\/template-versions\/51\/structure/, { sheets: [{ code: 'Wells', nameL10n: name('Wells'), tables: [{ code: 'Intake', nameL10n: name('Intake') }] }] }],
  [/\/templates/, { items: [{ id: 5, code: 'Zeta', nameL10n: name('Zeta plan'), isArchived: false }, { id: 6, code: 'Old', nameL10n: name('Old plan'), isArchived: true }], total: 2 }],
  [/\/permit-types/, { items: [{ code: 'NOISE', nameL10n: name('Noise'), tables: [{ code: 'NIGHT', nameL10n: name('Night values') }] }], total: 1, nextCursor: null }],
  [/\/registries/, [{ code: 'PUMPS', nameL10n: name('Pumps') }]],
  [/\/calc-subjects/, [{ code: 'K1', name: 'Kiln', isActive: true, permitTypeCode: 'NOISE' }, { code: 'K2', name: 'Cold kiln', isActive: false, permitTypeCode: null }]],
];
vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: vi.fn((url: string) => Promise.resolve(answers.find(([path]) => path.test(url))?.[1] ?? [])),
}));

afterEach(cleanup);

const now: { value: SourcePick } = { value: EmptySourcePick };
async function shown(start: SourcePick = EmptySourcePick): Promise<ReturnType<typeof userEvent.setup>> {
  now.value = start;
  function Harness(): JSX.Element {
    const [pick, setPick] = useState(start);
    now.value = pick;
    return <SourceTablePicker value={pick} onChange={setPick} />;
  }

  render(
    <TestProviders>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <Harness />
      </QueryClientProvider>
    </TestProviders>,
  );
  await screen.findByRole('button', { name: 'Pumps' });
  await screen.findByRole('button', { name: 'Night values' });
  await screen.findByRole('button', { name: 'Zeta plan' });
  await screen.findByRole('button', { name: 'Kiln' });
  return userEvent.setup();
}

const said = (): string => document.querySelector('[data-dataset-row]')?.textContent ?? '';

describe('the catalogue of sources', () => {
  it('has what the system has, without what is archived or switched off', async () => {
    await shown();
    expect(screen.queryByRole('button', { name: 'Old plan' })).toBeNull();
    expect(screen.queryByRole('button', { name: 'Cold kiln' })).toBeNull();
    for (const level of ['flow', 'variant', 'component']) expect(screen.getByRole('button', { name: level })).toBeTruthy();
    expect(said()).toBe('Choose what one row of the dataset is');
  });

  it.each([
    ['Noise', { shape: 'Permit', base: { permitType: 'NOISE' } }, 'One row is a permit of the type «Noise»'],
    ['Night values', { shape: 'PermitTable', base: { permitType: 'NOISE', table: 'NIGHT' } }, 'One row is a row of the table «Night values» of a permit «Noise»A permit stands in as many rows as its table has.'],
    ['Pumps', { shape: 'Registry', base: { registry: 'PUMPS' } }, 'One row is an entry of the registry «Pumps»'],
    ['component', { shape: 'GasComposition', base: { gasLevel: 'Component' } }, 'One row is a component of a variant of a gas flowA flow stands in as many rows as its variants have components.'],
    ['Kiln', { shape: 'CalcSubject', calcSubjectCode: 'K1', calcPermitType: 'NOISE' }, 'One row is a result row of the external calculation «Kiln»'],
  ])('%s is chosen with one click, and it is said what one row is', async (entry, pick, sentence) => {
    const user = await shown();
    await user.click(screen.getByRole('button', { name: entry }));
    expect(now.value).toMatchObject(pick);
    expect(screen.getByRole('button', { name: entry }).getAttribute('aria-pressed')).toBe('true');
    expect(said()).toBe(sentence);
  });

  it('opens the tables of a template and keeps the form of the rows', async () => {
    const user = await shown({ ...EmptySourcePick, shape: 'MonthRows' });
    await user.click(screen.getByRole('button', { name: 'Zeta plan' }));
    await user.click(await screen.findByRole('button', { name: 'Wells / Intake' }));
    expect(now.value).toMatchObject({ shape: 'MonthRows', templateCode: 'Zeta', sheetCode: 'Wells', tableCode: 'Intake' });
    expect(said()).toContain('One row is a month of a row of the table «Intake»');
    expect(pickSource(now.value)).toMatchObject({ templateCode: 'Zeta', tableCode: 'Intake' });
  });

  it('keeps the answers about drafts and validity when another thing is chosen', async () => {
    const user = await shown({ ...EmptySourcePick, shape: 'Registry', base: { registry: 'PUMPS', drafts: 'LeaveOut', notInForce: 'LeaveOut', inForce: 'Today' } });
    await user.click(screen.getByRole('button', { name: 'Noise' }));
    expect(now.value.base).toMatchObject({ permitType: 'NOISE', drafts: 'LeaveOut', notInForce: 'LeaveOut', inForce: 'Today' });
    expect(now.value.base?.registry).toBeUndefined();
  });

  it('finds by name and by code, and shows what a table belongs to', async () => {
    const user = await shown();
    const field = screen.getByRole('textbox', { name: 'What the system has' });
    await user.type(field, 'night');
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Pumps' })).toBeNull());
    expect(within(screen.getByRole('group', { name: 'Permits' })).getAllByRole('button').map((b) => b.textContent)).toEqual(['Noise', 'Night values']);
    await user.clear(field);
    await user.type(field, 'pumps');
    expect(screen.getByRole('button', { name: 'Pumps' })).toBeTruthy();
    await user.type(field, '-none');
    expect(screen.getByText(/Nothing has this name or code/)).toBeTruthy();
  });

  it('is one stop of Tab, with arrows inside', async () => {
    const user = await shown();
    await user.click(screen.getByRole('textbox', { name: 'What the system has' }));
    await user.tab();
    expect(document.activeElement?.textContent).toBe('Zeta plan');
    await user.keyboard('{ArrowDown}{ArrowDown}{Enter}');
    expect(now.value).toMatchObject({ shape: 'PermitTable', base: { table: 'NIGHT' } });
    await user.keyboard('{End}');
    expect(document.activeElement?.textContent).toBe('Kiln');
    await user.keyboard('{Home}{ArrowUp}');
    expect(document.activeElement?.textContent).toBe('Zeta plan');
  });
});
