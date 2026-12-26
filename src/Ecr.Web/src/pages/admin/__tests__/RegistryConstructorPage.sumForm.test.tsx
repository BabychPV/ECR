import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter, Route, Routes } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { RegistryConstructorPage } from '@/pages/admin/RegistryConstructorPage';
import { testTheme } from '@/test/render';

/**
 * An open form "Sum of the parts" is work that is not in the rule yet. The buttons that save stand above the tabs, and a tab that is left is
 * unmounted: neither may drop what is typed without a word.
 *
 * Mutations: do not block the save - red "blocked"; keep the values in the form - red "another tab"; keep one form only - red "another rule".
 */
const text = (en: string) => ({ values: { en } });
const field = (code: string, dataType: string, lookupRegistryDefId: number | null = null) => ({
  id: 41, code, nameL10n: text(code), dataType, isRequired: false, isScopeField: false, lookupRegistryDefId, unitId: null,
});
const rule = (id: number, code: string) => ({
  id, code, ruleKind: 'Expression', expression: '[NAME] > 0', severity: 'Warning', messageL10n: text(code), parametersJson: null, isActive: true,
});
const Whole = {
  id: 4, code: 'WHOLE', nameL10n: text('Whole'), isTemporal: false, sourceKind: 'Local', definitionVersion: 3, dataRevision: 1,
  fields: [field('NAME', 'Decimal')], relations: [], rules: [rule(1, 'FIRST'), rule(2, 'SECOND')], mappings: [],
};
const Part = {
  ...Whole, id: 5, code: 'PART', nameL10n: text('Part'), fields: [field('PARENT', 'Lookup', 4), field('SHARE', 'Decimal')], rules: [],
  relations: [{ kind: 'Composition', fieldCode: 'PARENT', targetRegistryDefId: 4, targetRegistryCode: 'WHOLE', linkKind: null, linkCount: null }],
};
const Session = {
  denies: [], grants: {}, isSimulation: false, language: 'en', mustChangePassword: false, simulatedForUserId: null, userId: 9, userName: 'tester',
  permissions: ['Registry.View', 'Registry.EditDefinition', 'Registry.Publish'],
};

const answers: readonly (readonly [string, unknown])[] = [
  ['/api/v1/me', Session],
  ['/api/v1/users', { items: [], totalCount: 0 }],
  ['/PART/definition', Part],
  ['/WHOLE/definition', Whole],
  ['/definition/draft', { draft: null }],
  ['/history', { items: [] }],
  ['/api/v1/registries', [Whole, Part]],
];

beforeEach(async () => {
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const path = String(input).split('?')[0] ?? '';
    const body = path.includes('/ui-strings/')
      ? { languageCode: 'en', revision: 1, strings: {} }
      : (answers.find(([end]) => path.endsWith(end))?.[1] ?? null);
    return new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });
  }));
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter initialEntries={['/admin/registries/WHOLE/definition']}>
          <Routes>
            <Route path="/admin/registries/:code/definition" element={<RegistryConstructorPage />} />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
  fireEvent.click(await screen.findByRole('tab', { name: /registries\.tabRules/ }));
  fireEvent.change(await screen.findByRole('textbox', { name: /registries\.reason/ }), { target: { value: 'why' } });
});

afterEach(() => {
  vi.unstubAllGlobals();
});

const button = (mark: string): HTMLButtonElement => {
  const found = document.querySelector<HTMLButtonElement>(`[data-${mark}]`);
  if (found === null) throw new Error(`no button ${mark}`);
  return found;
};
/** Off and with a reason: the button stays in the tab order (C10). */
const isOff = (mark: string): boolean => button(mark).getAttribute('aria-disabled') === 'true';
const open = async (code: string): Promise<void> => {
  fireEvent.click(await screen.findByRole('button', { name: new RegExp(`registries\\.rules\\.chooseSum.*${code}`) }));
  await screen.findAllByRole('textbox', { name: /registries\.rules\.target/ });
};
const targets = (): string[] =>
  screen.queryAllByRole<HTMLInputElement>('textbox', { name: /registries\.rules\.target/ }).map((box) => box.value);
const type = (index: number, value: string): void => {
  const box = screen.getAllByRole('textbox', { name: /registries\.rules\.target/ })[index];
  if (box === undefined) throw new Error(`no form ${index}`);
  fireEvent.change(box, { target: { value } });
};

describe('RegistryConstructorPage: an open form "Sum of the parts"', () => {
  it('saving is blocked with the reason until the form is used or cancelled', async () => {
    await vi.waitFor(() => expect(isOff('save-draft')).toBe(false));
    await open('FIRST');

    expect(isOff('save-draft')).toBe(true);
    expect(isOff('save-and-publish')).toBe(true);
    expect(screen.getByTestId('registry-save-blocked').textContent).toContain('registries.rules.sumOpen');

    fireEvent.click(screen.getByRole('button', { name: /common\.cancel/ }));
    expect(isOff('save-draft')).toBe(false);
    expect(screen.queryByText(/registries\.rules\.sumOpen/)).toBeNull();
  });

  it('what is typed is there after another tab', async () => {
    await open('FIRST');
    type(0, '100');
    fireEvent.click(screen.getByRole('tab', { name: /registries\.tabFields/ }));
    await vi.waitFor(() => expect(targets()).toEqual([]));
    fireEvent.click(screen.getByRole('tab', { name: /registries\.tabRules/ }));

    await vi.waitFor(() => expect(targets()).toEqual(['100']));
  });

  it('the form of another rule leaves this one as it is', async () => {
    await open('FIRST');
    type(0, '100');
    await open('SECOND');

    await vi.waitFor(() => expect(targets()).toEqual(['100', '']));
  });
});
