import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MethodologiesPage } from '@/pages/admin/MethodologiesPage';
import { methodologyMatches, methodologyTitle, versionBadge, versionModes } from '@/features/methodologies/versionModeLabels';
import { testTheme } from '@/test/render';

/**
 * ✎ DOCUX (UI review 27.11): methodology list — «ECW_C05_01 (ECW_C05_01)», raw modes «LEGACY · ERRORSONLY», 100+
 * rows without search. Now the code once, modes in words with an explanation, search by code and name (value in the address).
 */
function version(id: number): Record<string, unknown> {
  return {
    id,
    versionNumber: 1,
    engine: 'Script',
    level: 'Configuration',
    status: 'Published',
    effectiveFrom: null,
    numericMode: 'Legacy',
    calendarMode: 'Actual',
    traceLevel: 'ErrorsOnly',
  };
}

// ✎ AC-15/16: three versions (imported effective dates are artificial) — the list shows only the current one, the rest behind «N earlier versions».
const manyVersions = [
  { ...version(31), versionNumber: '1', effectiveFrom: '2024-01-01' },
  { ...version(32), versionNumber: '2', effectiveFrom: '2024-01-02' },
  { ...version(33), versionNumber: '3', effectiveFrom: '2024-01-03' },
];

const methodologies = [
  { id: 1, code: 'ECW_C05_01', nameL10n: { values: { en: 'ECW_C05_01' } }, versions: [version(10)] },
  { id: 3, code: 'ECW_MANY', nameL10n: { values: { en: 'Many versions' } }, versions: manyVersions },
  { id: 2, code: 'ECW_GAS', nameL10n: { values: { en: 'Gas flaring' } }, versions: [version(20)] },
  // ✎ b12-ui-polish AC-2: a library without versions; the name differs from the code only by case.
  { id: 4, code: 'COMMON', nameL10n: { values: { en: 'Common' } }, versions: [] },
];

const json = (body: unknown): Response => new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

function show(): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.endsWith('/api/v1/me')) {
        return json({ denies: [], grants: {}, isSimulation: false, language: 'en', mustChangePassword: false, permissions: [], simulatedForUserId: null, userId: 1, userName: 'tester' });
      }
      if (url.includes('/api/v1/methodologies')) return json(methodologies);
      return json(null);
    }),
  );
  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <MethodologiesPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

afterEach(() => vi.unstubAllGlobals());

describe('versionModeLabels', () => {
  it('B-16: versionBadge — коротка назва режиму, повний текст у підказці; невідоме — як є', () => {
    expect(versionBadge({ numericMode: 'Legacy', traceLevel: 'ErrorsOnly' })).toEqual({
      label: '⟦methodologies.mode.badge.Legacy⟧',
      hint: '⟦methodologies.mode.numeric.Legacy⟧ · ⟦methodologies.mode.trace.ErrorsOnly⟧. ⟦methodologies.mode.numeric.LegacyHint⟧ ⟦methodologies.mode.trace.ErrorsOnlyHint⟧',
    });
    expect(versionBadge({ numericMode: 'Strict', traceLevel: 'Full' }).label).toBe('⟦methodologies.mode.badge.Strict⟧');
    expect(versionBadge({ numericMode: 'Future', traceLevel: 'Off' }).label).toBe('Future');
  });

  it('режими словами й пояснення; невідоме значення — як є', () => {
    expect(versionModes({ numericMode: 'Legacy', traceLevel: 'ErrorsOnly' })).toEqual({
      label: '⟦methodologies.mode.numeric.Legacy⟧ · ⟦methodologies.mode.trace.ErrorsOnly⟧',
      hint: '⟦methodologies.mode.numeric.LegacyHint⟧ ⟦methodologies.mode.trace.ErrorsOnlyHint⟧',
    });
    expect(versionModes({ numericMode: 'Strict', traceLevel: 'Full', calendarMode: 'Fixed360' }).label).toBe(
      '⟦methodologies.mode.numeric.Strict⟧ · ⟦methodologies.mode.calendar.Fixed360⟧ · ⟦methodologies.mode.trace.Full⟧',
    );
    expect(versionModes({ numericMode: 'Future', traceLevel: 'Off' }).label).toBe('Future · ⟦methodologies.mode.trace.Off⟧');
  });

  it('назва = код (чи порожня) — код один раз; пошук за кодом і назвою без регістру', () => {
    expect(methodologyTitle('ECW_C05_01', 'ECW_C05_01')).toEqual({ name: 'ECW_C05_01', code: null });
    expect(methodologyTitle(' ', 'ECW_X')).toEqual({ name: 'ECW_X', code: null });
    expect(methodologyTitle('Gas flaring', 'ECW_GAS')).toEqual({ name: 'Gas flaring', code: 'ECW_GAS' });
    // ✎ b12-ui-polish AC-2: «Common (COMMON)» — the same word differing only by case — also once.
    expect(methodologyTitle('Common', 'COMMON')).toEqual({ name: 'COMMON', code: null });
    expect(methodologyMatches('c05', 'ECW_C05_01', 'ECW_C05_01')).toBe(true);
    expect(methodologyMatches('FLAR', 'Gas flaring', 'ECW_GAS')).toBe(true);
    expect(methodologyMatches('coal', 'Gas flaring', 'ECW_GAS')).toBe(false);
  });
});

describe('MethodologiesPage: огляд UI', () => {
  it('b12-ui-polish AC-2: методологія без версій — пояснення замість порожнього рядка, назва не дублюється', async () => {
    show();
    const row = (await screen.findByText('COMMON')).closest('tr') as HTMLElement;
    expect(row.textContent).not.toContain('(COMMON)');
    expect(row.querySelector('[data-methodology-no-versions]')?.textContent).toBe('⟦methodologies.noVersions⟧');
    expect(row.querySelectorAll('[data-methodology-version]')).toHaveLength(0);
    // A methodology with one version has no explanation.
    expect(document.querySelector('[data-methodology-row="ECW_GAS"] [data-methodology-no-versions]')).toBeNull();
  });

  it('код один раз, режими словами, пошук звужує перелік', async () => {
    show();
    const first = await screen.findByText('ECW_C05_01');
    expect(first.closest('tr')?.textContent).not.toContain('(ECW_C05_01)');
    expect(screen.getByText('(ECW_GAS)')).toBeTruthy();
    const modes = document.querySelector('[data-version-modes]');
    // ✎ B-16: short badge; the full decoding (Legacy numbers · trace: errors only) — only in the hint (versionBadge).
    expect(modes?.textContent).toBe('⟦methodologies.mode.badge.Legacy⟧');
    expect(document.body.textContent).not.toMatch(/ErrorsOnly(?!⟧|Hint)/);

    fireEvent.change(screen.getByLabelText('⟦methodologies.search⟧'), { target: { value: 'flaring' } });
    await waitFor(() => expect(document.querySelectorAll('[data-methodology-row]')).toHaveLength(1));
    expect(document.querySelector('[data-methodology-row]')?.getAttribute('data-methodology-row')).toBe('ECW_GAS');

    fireEvent.change(screen.getByLabelText('⟦methodologies.search⟧'), { target: { value: 'nothing-like-this' } });
    await waitFor(() => expect(document.querySelector('[data-methodologies-no-match]')).not.toBeNull());
  });

  it('AC-15/16: лише чинна версія, решта — за «N earlier versions»; без рівня й без дати набуття чинності', async () => {
    show();
    const row = (await screen.findByText('Many versions')).closest('tr') as HTMLElement;
    // The current one — with the latest date ≤ today (version 3); the rest is hidden.
    expect(row.querySelectorAll('[data-methodology-version]')).toHaveLength(1);
    expect(row.querySelector('[data-methodology-version]')?.getAttribute('data-methodology-version')).toBe('33');
    const toggle = row.querySelector('[data-earlier-versions]') as HTMLElement;
    expect(toggle.getAttribute('data-earlier-versions')).toBe('2');
    expect(toggle.getAttribute('aria-expanded')).toBe('false');
    // Neither the level («Configuration») nor the artificial dates in the list.
    expect(document.body.textContent).not.toMatch(/Configuration/i);
    expect(document.body.textContent).not.toMatch(/2024|Jan 1/);

    fireEvent.click(toggle);
    await waitFor(() => expect(row.querySelectorAll('[data-methodology-version]')).toHaveLength(3));
    expect(toggle.getAttribute('aria-expanded')).toBe('true');
    // A methodology with one version has no «earlier» button.
    expect(document.querySelector('[data-methodology-row="ECW_GAS"] [data-earlier-versions]')).toBeNull();
  });
});
