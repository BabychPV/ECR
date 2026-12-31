import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, configure, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { loadCatalog } from '@/shared/i18n';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { testTheme } from '@/test/render';
import type { GasComponent, GasSumCheck, GasVersion } from '../api';
import { VersionEditorModal, type VersionEditorTarget } from '../VersionEditorModal';

/**
 * Gas composition version editor (D-610): live Σ, a sum off 100 % is a finding and not a refusal, a "Previous" column with change marks and
 * `decimal` values as full-precision strings — an unchanged FLERT value goes to the server as the same string.
 *
 * ⛔ Proof: add `!off` to `canSave` → "a sum off 100 %…" is red (the button is not available);
 * return `Number(...)` into `parse` → "unchanged values…" is red (`0.0169820827685202` → `0.0169820827685202` only
 * by chance; `97.1234567890123456` is rounded to `97.12345678901235`).
 */
configure({ asyncUtilTimeout: 10_000 });

const Components: GasComponent[] = [
  { code: 'Methane', names: {}, formula: 'CH4', mw: '16.043', group: 'hydrocarbon' },
  { code: 'Ethane', names: {}, formula: 'C2H6', mw: '30.07', group: 'hydrocarbon' },
  { code: 'H2S', names: {}, formula: null, mw: null, group: 'sulphur' },
  { code: 'COS', names: { en: 'Carbonyl sulphide, plant name' }, formula: null, mw: null, group: 'sulphur' },
  { code: 'CN1_2', names: {}, formula: null, mw: null, group: 'hydrocarbon' },
];

const version = (id: number, from: string, to: string | null, components: Array<[string, string]>): GasVersion => ({
  id,
  validFrom: from,
  validTo: to,
  temperatureC: '20',
  densityOp: null,
  mwHysys: null,
  z: null,
  ruleParse: null,
  legacyTypeId: null,
  legacyCompositionId: null,
  flertAliases: null,
  sum: String(components.reduce((s, [, v]) => s + Number(v), 0)),
  noComposition: components.length === 0,
  components: components.map(([code, molPct]) => ({ code, molPct })),
  locks: [],
});

beforeAll(async () => {
  vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ languageCode: 'en', revision: 1, strings: Catalog }))));
  await loadCatalog('en', 'private');
  vi.unstubAllGlobals();
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

const Check: GasSumCheck = { registryCode: 'CASES', ruleCode: 'PARTS_SUM', tolerance: '0.5', lowSumBelow: '90' };

function show(target: VersionEditorTarget, onSaved = vi.fn(), sumCheck: GasSumCheck = Check, onClose = vi.fn(), client = new QueryClient()): ReturnType<typeof vi.fn> {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <VersionEditorModal streamId={5} target={target} components={Components} sumCheck={sumCheck} onClose={onClose} onSaved={onSaved} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  return onSaved;
}

const input = (name: string): HTMLInputElement =>
  screen.getByRole('textbox', { name: `${name}, ${Catalog['gasComposition.editor.value']!}` });

const saveButton = (): HTMLButtonElement => screen.getByRole('button', { name: Catalog['gasComposition.editor.save']! });

describe('D-610: редактор версії складу газу', () => {
  it('компонент показано людською назвою поруч із кодом: власна з довідника, інакше типова; без назви — сам код', () => {
    show({ kind: 'newCase' });

    // Default name from the string catalog, the code stays visible.
    expect(input(`${Catalog['gasComposition.component.H2S']!} (H2S)`)).toBeTruthy();
    expect(screen.getAllByTestId('gas-component-code').map((n) => n.textContent)).toContain('H2S');
    // The COMPONENT record's own name overrides the default.
    expect(input('Carbonyl sulphide, plant name (COS)')).toBeTruthy();
    // A name equal to the code is not duplicated; an unknown code — only the code.
    expect(input('Methane')).toBeTruthy();
    expect(input('CN1_2')).toBeTruthy();
  });

  it('a sum off 100 % is a finding: the text says so and the version is saved without a confirmation', async () => {
    const calls: unknown[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (_url: RequestInfo | URL, init?: RequestInit) => {
        calls.push(JSON.parse(String(init?.body)));
        return new Response(JSON.stringify({ stream: null, queuedYears: [], failedYears: [] }), {
          headers: { 'Content-Type': 'application/json' },
        });
      }),
    );
    const previous = version(1, '2022-01-01', null, [['Methane', '97'], ['Ethane', '3']]);
    const onSaved = show({ kind: 'new', caseName: '370 Winter', copyFrom: previous });

    fireEvent.change(input('Methane'), { target: { value: '90' } });
    expect(screen.getByTestId('gas-sum').textContent).toContain('93');
    expect(saveButton().disabled).toBe(false);
    expect(screen.queryByRole('checkbox', { name: /93/ })).toBeNull();
    expect(screen.getByTestId('gas-sum-text').textContent).toBe(
      Catalog['gasComposition.editor.sumOff']!.replace('{diff}', '7').replace('{tolerance}', '0.5').replace('{rule}', 'PARTS_SUM'),
    );
    fireEvent.click(saveButton());

    await waitFor(() => expect(onSaved).toHaveBeenCalled());
    expect(calls[0]).toMatchObject({ caseName: '370 Winter' });
    expect((calls[0] as { components: unknown[] }).components).toEqual([
      { code: 'Methane', molPct: '90' },
      { code: 'Ethane', molPct: '3' },
    ]);
  });

  it('a version without components is saved without a confirmation too', () => {
    const previous = version(1, '2022-01-01', null, []);
    show({ kind: 'new', caseName: '370 Winter', copyFrom: previous });

    expect(saveButton().disabled).toBe(false);
    expect(screen.getByTestId('gas-sum-text').textContent).toBe(Catalog['gasComposition.editor.sumEmpty']);
  });

  it('the allowed deviation is the one of the rule; without a rule the text says that nothing is compared', () => {
    const wide = version(1, '2022-01-01', null, [['Methane', '97']]);
    show({ kind: 'new', caseName: 'A', copyFrom: wide }, vi.fn(), { ...Check, tolerance: '3' });
    expect(screen.getByTestId('gas-sum-text').textContent).toBe(Catalog['gasComposition.editor.sumOk']!.replace('{tolerance}', '3'));
    cleanup();

    show({ kind: 'new', caseName: 'A', copyFrom: wide }, vi.fn(), { registryCode: 'CASES', ruleCode: null, tolerance: null, lowSumBelow: '90' });
    expect(screen.getByTestId('gas-sum-text').textContent).toBe(Catalog['gasComposition.sumNotChecked']!.replace('{registry}', 'CASES'));
    cleanup();

    // The rule is there, but its tolerance is not a number.
    show({ kind: 'new', caseName: 'A', copyFrom: wide }, vi.fn(), { registryCode: 'CASES', ruleCode: 'SUM', tolerance: null, lowSumBelow: '90' });
    expect(screen.getByTestId('gas-sum-text').textContent).toBe(
      Catalog['gasComposition.sumBadTolerance']!.replace('{registry}', 'CASES').replace('{rule}', 'SUM'),
    );
  });

  it('колонка «Попередня» і позначка зміненого компонента', () => {
    const previous = version(1, '2022-01-01', '2026-07-01', [['Methane', '97'], ['Ethane', '3']]);
    const current = version(2, '2026-07-01', null, [['Methane', '99'], ['H2S', '1']]);
    show({ kind: 'edit', caseName: '370 Winter', version: current, previous, readOnly: false });

    expect(screen.getAllByRole('columnheader', { name: Catalog['gasComposition.editor.previous']! }).length).toBeGreaterThan(0);
    const changed = document.querySelectorAll('[data-changed]');
    // Methane 97 → 99, Ethane 3 → 0, H2S 0 → 1.
    expect(changed).toHaveLength(3);
  });

  it('незмінені значення повної точності йдуть на сервер тим самим рядком', async () => {
    const calls: unknown[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (_url: RequestInfo | URL, init?: RequestInit) => {
        calls.push(JSON.parse(String(init?.body)));
        return new Response(JSON.stringify({ stream: null, queuedYears: [], failedYears: [] }), {
          headers: { 'Content-Type': 'application/json' },
        });
      }),
    );
    const exact = version(7, '2022-01-01', null, [['Methane', '97.1234567890123456'], ['Ethane', '2.8765432109876544']]);
    const onSaved = show({ kind: 'edit', caseName: 'SOR', version: exact, previous: undefined, readOnly: false });

    fireEvent.change(screen.getByRole('textbox', { name: Catalog['gasComposition.editor.temperature']! }), { target: { value: '21' } });
    fireEvent.click(saveButton());

    await waitFor(() => expect(onSaved).toHaveBeenCalled());
    expect((calls[0] as { components: unknown[] }).components).toEqual([
      { code: 'Methane', molPct: '97.1234567890123456' },
      { code: 'Ethane', molPct: '2.8765432109876544' },
    ]);
    expect(calls[0]).toMatchObject({ temperatureC: '21', validFrom: '2022-01-01' });
  });

  // AC-2 of card number-format-consistent. ⛔ Proof: `parse` without `expandExponentInput` and a field without expansion on blur →
  // "1e-9" is a "not a number" error, saving is unavailable; the test is red.
  it('AC-2: введене «1e-9» приймається і йде на сервер тим самим значенням звичайним десятковим', async () => {
    const calls: unknown[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (_url: RequestInfo | URL, init?: RequestInit) => {
        calls.push(JSON.parse(String(init?.body)));
        return new Response(JSON.stringify({ stream: null, queuedYears: [], failedYears: [] }), {
          headers: { 'Content-Type': 'application/json' },
        });
      }),
    );
    const exact = version(8, '2022-01-01', null, [['Methane', '100']]);
    const onSaved = show({ kind: 'edit', caseName: 'SOR', version: exact, previous: undefined, readOnly: false });

    // Without blur — parsing already accepts the exponent (saving with Enter does not wait for blur).
    fireEvent.change(input(`${Catalog['gasComposition.component.H2S']!} (H2S)`), { target: { value: '1e-9' } });
    expect(screen.queryByText(Catalog['gasComposition.editor.invalidNumber']!)).toBeNull();
    fireEvent.blur(input(`${Catalog['gasComposition.component.H2S']!} (H2S)`));
    expect(input(`${Catalog['gasComposition.component.H2S']!} (H2S)`).value).toBe('0.000000001');
    fireEvent.click(saveButton());

    await waitFor(() => expect(onSaved).toHaveBeenCalled());
    expect((calls[0] as { components: unknown[] }).components).toEqual([
      { code: 'Methane', molPct: '100' },
      { code: 'H2S', molPct: '0.000000001' },
    ]);
  });

  // F418. ⛔ Proof: without `mergeTyped` in `onError` the untouched temperature stays old; without `setOpened` the second save sends "v1" again.
  it('changed by someone else meanwhile: typed values stay, untouched ones follow, and the next save goes from the new version', async () => {
    const sent: Array<Record<string, unknown>> = [];
    const mine = { ...version(7, '2022-01-01', null, [['Methane', '97'], ['Ethane', '3']]), version: 'v1' };
    const theirs = { ...version(7, '2022-01-01', null, [['Methane', '95'], ['Ethane', '3']]), temperatureC: '25', version: 'v2' };
    vi.stubGlobal(
      'fetch',
      vi.fn(async (_url: RequestInfo | URL, init?: RequestInit) => {
        const json = (body: unknown, status = 200): Response =>
          new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
        if (init?.method !== 'PUT') return json({ id: 5, cases: [{ name: 'SOR', versions: [theirs] }] });
        sent.push(JSON.parse(String(init.body)) as Record<string, unknown>);
        return sent.length === 1
          ? json({ title: 'Changed', status: 409, errorCode: 'ECR-REG-4093', messageKey: 'err.ECR-REG-4093.gasVersionChanged', correlationId: 'c' }, 409)
          : json({ stream: null, queuedYears: [], failedYears: [] });
      }),
    );
    const onSaved = show({ kind: 'edit', caseName: 'SOR', version: mine, previous: undefined, readOnly: false });
    const temperature = (): HTMLInputElement => screen.getByRole('textbox', { name: Catalog['gasComposition.editor.temperature']! });

    fireEvent.change(input('Methane'), { target: { value: '96' } });
    fireEvent.click(saveButton());

    const notice = await screen.findByTestId('gas-changed-meanwhile');
    expect(notice.textContent).toContain('Methane');
    expect(notice.textContent).toContain('95');
    expect(input('Methane').value).toBe('96');
    expect(temperature().value).toBe('25');
    expect(onSaved).not.toHaveBeenCalled();

    await waitFor(() => expect(saveButton().disabled).toBe(false));
    fireEvent.click(saveButton());
    await waitFor(() => expect(onSaved).toHaveBeenCalled());
    expect(sent.map((body) => body['baseVersion'])).toEqual(['v1', 'v2']);
    expect(sent[1]).toMatchObject({ temperatureC: '25' });
  });

  // F418. ⛔ Proof: without `setGone` nothing says so and saving stays on; closing the form instead loses the typed value.
  it('deleted by someone else meanwhile: the typed value stays, saving is off and everything read before is read again', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () =>
        new Response(JSON.stringify({ title: 'Gone', status: 404, errorCode: 'ECR-REG-0404', messageKey: 'err.ECR-REG-0404.gasCompositionVersion', correlationId: 'c' }), {
          status: 404,
          headers: { 'Content-Type': 'application/json' },
        }),
      ),
    );
    const client = new QueryClient();
    client.setQueryData(['gasComposition', 'streams'], { streams: [] });
    client.setQueryData(['gasComposition', 'stream', 5], { id: 5, cases: [] });
    const onClose = vi.fn();
    const onSaved = show({ kind: 'edit', caseName: 'SOR', version: version(7, '2022-01-01', null, [['Methane', '100']]), previous: undefined, readOnly: false }, vi.fn(), Check, onClose, client);

    fireEvent.change(input('Methane'), { target: { value: '99.5' } });
    fireEvent.click(saveButton());

    expect((await screen.findByTestId('gas-gone-meanwhile')).textContent).toBe(Catalog['gasComposition.goneMeanwhile']);
    expect(input('Methane').value).toBe('99.5');
    expect(saveButton().disabled).toBe(true);
    expect(onClose).not.toHaveBeenCalled();
    expect(client.getQueryState(['gasComposition', 'streams'])?.isInvalidated).toBe(true);
    expect(client.getQueryState(['gasComposition', 'stream', 5])?.isInvalidated).toBe(true);
    expect(onSaved).not.toHaveBeenCalled();
  });

  it('замкнена версія — лише перегляд: поля незмінні, кнопки збереження немає', () => {
    const locked = { ...version(3, '2025-01-01', null, [['Methane', '100']]), locks: [{ period: '2025-03', reason: 'approved' }] };
    show({ kind: 'edit', caseName: 'SOR', version: locked, previous: undefined, readOnly: true });

    expect(screen.getByTestId('gas-version-locked').textContent).toContain('2025-03');
    expect(input('Methane').readOnly).toBe(true);
    expect(screen.queryByRole('button', { name: Catalog['gasComposition.editor.save']! })).toBeNull();
  });
});
