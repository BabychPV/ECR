import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { MethodologyDraftVersionDto } from '@/api/types';
import { MethodologyModesForm } from '@/features/methodologies/MethodologyContentPanels';
import { testTheme } from '@/test/render';

/**
 * Audit 2026-09-16, §10.5 (High, silent data corruption): the modes form
 * showed and could save the modes of the WRONG version.
 *
 * ⛔ The local state (`numericMode`/`calendarMode`/`traceLevel`) was filled
 * only once — with the initial value of `useState` on mount. The form
 * renders from the prop `version = selected` of the same list
 * (`MethodologyVersionsPage.tsx`), and switching the version in the list CHANGES THE PROP
 * without remounting the component: the `Select`s kept the values of the previous
 * version, visually indistinguishable from genuine ones.
 *
 * **Scenario:** the admin opens version A (Legacy/Actual/Off), clicks version B
 * (Strict/Fixed365/Full) — the Selects still show A. "Save modes"
 * sends `saveMethodologyModes(methodologyId, B.id, { …A's values })`, silently
 * overwriting B's modes with A's values. The cost is named in the code's own comments:
 * the first two modes "silently change ALL numbers of the version without changing
 * any formula" (`FR-9.9`, `FR-16.11`).
 *
 * ✎ Here `Select` was replaced by a light `<select>` "for the same reason as in
 * `CreateMappingModal.targetKindReset`" — i.e. because of a supposed Mantine
 * hang under jsdom. The cause of the hang was found and eliminated (jsdom ↔ nwsapi
 * recursion on state pseudo-classes — comment in `src/test/setup.ts`),
 * so the modes are read and changed in real `Select`s.
 */

function version(
  id: number,
  numericMode: 'Legacy' | 'Strict',
  calendarMode: 'Actual' | 'Fixed365' | 'Fixed360',
  traceLevel: 'Off' | 'ErrorsOnly' | 'Full',
): MethodologyDraftVersionDto {
  return {
    calendarMode,
    createdByUserId: 1,
    effectiveFrom: null,
    id,
    isEditable: true,
    level: 'Configuration',
    numericMode,
    status: 'Draft',
    traceLevel,
    versionNumber: `v${id}`,
  };
}

const VersionA = version(11, 'Legacy', 'Actual', 'Off');
const VersionB = version(22, 'Strict', 'Fixed365', 'Full');

/** Addresses and bodies of the sent `PUT …/modes`. */
const saved: { url: string; body: Record<string, unknown> }[] = [];

function mockServer(): void {
  saved.length = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);

      if (init?.method === 'PUT' && url.includes('/modes')) {
        saved.push({ url, body: JSON.parse(String(init.body)) as Record<string, unknown> });
      }

      return new Response(JSON.stringify(VersionB), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
}

const NumericLabel = '⟦methodologies.numericMode⟧';
const CalendarLabel = '⟦methodologies.calendarMode⟧';
const TraceLabel = '⟦methodologies.traceLevel⟧';

function show(): { switchToB: () => void } {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  function Harness({ selected }: { selected: MethodologyDraftVersionDto }): JSX.Element {
    return (
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={client}>
          <MethodologyModesForm methodologyId={7} version={selected} editable />
        </QueryClientProvider>
      </MantineProvider>
    );
  }

  const view = render(<Harness selected={VersionA} />);

  // ⛔ Precisely `rerender`, not a repeated `render`: switching the version in the list
  // CHANGES THE PROP of the same mounted component. A new `render` would create
  // a new instance and the defect would not reproduce at all.
  return { switchToB: () => view.rerender(<Harness selected={VersionB} />) };
}

/**
 * ✎ Debts 27.11 (p. 3): the mode options are in words, like the list badges (`versionModeLabels`), and the saved value is the same
 * enumeration. The `Select` field shows the option LABEL; values are checked by the options' `value` attribute and the `PUT` body.
 */
const Label = {
  Legacy: '⟦methodologies.mode.numeric.Legacy⟧',
  Strict: '⟦methodologies.mode.numeric.Strict⟧',
  Actual: '⟦methodologies.mode.calendar.Actual⟧',
  Fixed365: '⟦methodologies.mode.calendar.Fixed365⟧',
  Fixed360: '⟦methodologies.mode.calendar.Fixed360⟧',
  Off: '⟦methodologies.mode.trace.Off⟧',
  ErrorsOnly: '⟦methodologies.mode.trace.ErrorsOnly⟧',
  Full: '⟦methodologies.mode.trace.Full⟧',
} as const;

/** The displayed label of the field (Mantine `Select` shows the label of the selected option). */
function valueOf(label: string): string {
  return (screen.getByLabelText(label) as HTMLInputElement).value;
}

/** Picks an option in a real `Select`: open the list and click the option. */
async function pick(label: string, option: string): Promise<void> {
  fireEvent.click(screen.getByLabelText(label));
  // ⚠ The options render in a portal outside the form — hence `screen`.
  fireEvent.click(await screen.findByRole('option', { name: option }));
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('MethodologyModesForm: перемикання версії перемальовує режими (§10.5)', () => {
  it('після переходу з версії A на B у полях стоять режими B', () => {
    mockServer();
    const { switchToB } = show();

    expect(valueOf(NumericLabel)).toBe(Label.Legacy);
    expect(valueOf(CalendarLabel)).toBe(Label.Actual);
    expect(valueOf(TraceLabel)).toBe(Label.Off);

    switchToB();

    // ⛔ Mutation proof (RED before the fix): the fields kept Legacy/Actual/Off —
    // the modes of ANOTHER version, visually indistinguishable from genuine ones.
    expect(valueOf(NumericLabel)).toBe(Label.Strict);
    expect(valueOf(CalendarLabel)).toBe(Label.Fixed365);
    expect(valueOf(TraceLabel)).toBe(Label.Full);
  });

  it('«Зберегти режими» після переходу надсилає режими B, а не A', async () => {
    mockServer();
    const { switchToB } = show();

    switchToB();
    fireEvent.click(screen.getByRole('button', { name: '⟦methodologies.saveModes⟧' }));

    await waitFor(() => expect(saved).toHaveLength(1));

    // The address was always correct — and that is why the defect was silent: the request went
    // to version B with A's values.
    expect(saved[0]?.url).toContain('/versions/22/modes');
    expect(saved[0]?.body).toEqual({
      numericMode: 'Strict',
      calendarMode: 'Fixed365',
      traceLevel: 'Full',
    });
  });

  it('правка, зроблена ПІСЛЯ переходу, не втрачається через синхронізацію', async () => {
    mockServer();
    const { switchToB } = show();

    switchToB();
    await pick(TraceLabel, Label.ErrorsOnly);

    // ⚠ The flip side of the fix: synchronization must fire EXACTLY on a version
    // change, not on every render — otherwise it would wipe out the admin's own choice
    // a moment after the click.
    expect(valueOf(TraceLabel)).toBe(Label.ErrorsOnly);

    fireEvent.click(screen.getByRole('button', { name: '⟦methodologies.saveModes⟧' }));
    await waitFor(() => expect(saved).toHaveLength(1));

    expect(saved[0]?.body).toEqual({
      numericMode: 'Strict',
      calendarMode: 'Fixed365',
      traceLevel: 'ErrorsOnly',
    });
  });

  it('опції — словами (як бейджі переліку), значення опцій — перелічення сервера', async () => {
    mockServer();
    show();

    const cases: readonly (readonly [string, readonly (keyof typeof Label)[]])[] = [
      [NumericLabel, ['Legacy', 'Strict']],
      [CalendarLabel, ['Actual', 'Fixed365', 'Fixed360']],
      [TraceLabel, ['Off', 'ErrorsOnly', 'Full']],
    ];
    for (const [field, values] of cases) {
      fireEvent.click(screen.getByRole('textbox', { name: field }));
      for (const value of values) {
        const option = await screen.findByRole('option', { name: Label[value] });
        expect(option.getAttribute('value')).toBe(value);

        // There is no raw value such as "ErrorsOnly" among the labels.
        expect(screen.queryByRole('option', { name: value })).toBeNull();
      }
    }
  });
});
