import { useState } from 'react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { renderWithQuery } from '@/test/render';
import type { CellWindow, CellWindowPreviewRequest } from '../bindingApi';

const previewCellWindow = vi.fn<(request: CellWindowPreviewRequest) => Promise<unknown>>();
vi.mock('@/features/piBinding/bindingApi', () => ({
  previewCellWindow: (request: CellWindowPreviewRequest) => previewCellWindow(request),
}));

import { CalendarWindow, MonthEndWindow } from '../windowPresets';
import { PreviewDebounceMs, WindowEditor } from '../WindowEditor';

function yearOf(year: number) {
  return {
    year,
    timeZoneId: 'Asia/Almaty',
    months: Array.from({ length: 12 }, (_, i) => ({
      month: i + 1,
      localFrom: `${String(year)}-${String(i + 1).padStart(2, '0')}-01T00:00`,
      localTo: `${String(year)}-${String(i + 2).padStart(2, '0')}-01T00:00`,
      fromUtc: '',
      toUtc: '',
    })),
  };
}

function Harness({ onWindow }: { onWindow: (w: CellWindow) => void }) {
  const [value, setValue] = useState<CellWindow>(CalendarWindow);

  return (
    <WindowEditor
      value={value}
      tableDefId={40}
      onChange={(next) => {
        setValue(next);
        onWindow(next);
      }}
    />
  );
}

function presetRadio(preset: string): HTMLInputElement {
  return screen.getByTestId(`window-preset-${preset}`) as HTMLInputElement;
}

/**
 * ✎ D-603 step 8: window preview — one `POST window-preview` per change (all 12 months in one response), and a series
 * of quick changes gives ONE request after the pause, not a request per change.
 *
 * Mutation proof: `useDebouncedValue(value, …)` → plain `value` in `WindowEditor` gives 4 requests instead of 2.
 */
describe('features/piBinding/WindowEditor', () => {
  beforeEach(() => {
    previewCellWindow.mockReset();
    previewCellWindow.mockImplementation(async (request) => yearOf(request.year));
  });

  it('межі 12 місяців від сервера: таблиця прев\'ю з поясом', async () => {
    renderWithQuery(<Harness onWindow={vi.fn()} />);

    await waitFor(() => expect(screen.getByTestId('window-preview')).toBeTruthy());
    expect(screen.getAllByRole('row')).toHaveLength(13);
    expect(previewCellWindow).toHaveBeenCalledTimes(1);
    expect(previewCellWindow.mock.calls[0]![0]).toMatchObject({ tableDefId: 40, window: CalendarWindow });
  });

  it('серія змін пресета — один запит прев\'ю після паузи, з останнім вікном', async () => {
    const onWindow = vi.fn();
    renderWithQuery(<Harness onWindow={onWindow} />);
    await waitFor(() => expect(previewCellWindow).toHaveBeenCalledTimes(1));

    fireEvent.click(presetRadio('shift'));
    fireEvent.click(presetRadio('custom'));
    fireEvent.click(presetRadio('monthEnd'));

    expect(onWindow).toHaveBeenCalledTimes(3);
    expect(onWindow.mock.calls.at(-1)![0]).toEqual(MonthEndWindow);

    // ✎ integ-pi-binding-next AC-4: the first change of a series goes at once (`leading`, no flash of the old window), the middle
    // one ("custom") does not, the last one goes after the pause.
    await waitFor(() => expect(previewCellWindow).toHaveBeenCalledTimes(3), { timeout: PreviewDebounceMs * 5 });
    // Another pause — and no late request for intermediate windows.
    await new Promise((resolve) => setTimeout(resolve, PreviewDebounceMs * 2));
    expect(previewCellWindow).toHaveBeenCalledTimes(3);
    expect(previewCellWindow.mock.calls[2]![0].window).toEqual(MonthEndWindow);
  });

  it('пресет «зсув»: поле дня межі змінює обидві межі', async () => {
    const onWindow = vi.fn();
    renderWithQuery(<Harness onWindow={onWindow} />);

    fireEvent.click(presetRadio('shift'));
    const day = await screen.findByDisplayValue('26');
    fireEvent.change(day, { target: { value: '21' } });

    expect(onWindow.mock.calls.at(-1)![0]).toMatchObject({ kind: 'Custom', startMonthOffset: -1, startDay: 21, endDay: 21 });
  });

  it('пресет «N днів до кінця місяця»: N початку й кінця — окремо, межа — день 1 − N', async () => {
    const onWindow = vi.fn();
    renderWithQuery(<Harness onWindow={onWindow} />);

    fireEvent.click(presetRadio('monthEnd'));
    expect(onWindow.mock.calls.at(-1)![0]).toEqual(MonthEndWindow);

    fireEvent.change(screen.getByTestId('window-month-end-end'), { target: { value: '3' } });
    expect(onWindow.mock.calls.at(-1)![0]).toMatchObject({ startMonthOffset: -1, startDay: 0, endMonthOffset: 0, endDay: -2 });

    fireEvent.change(screen.getByTestId('window-month-end-start'), { target: { value: '28' } });
    expect(onWindow.mock.calls.at(-1)![0]).toMatchObject({ startDay: -27, endDay: -2 });

    // N outside 1..28 does not change the window — but does not vanish silently: the field keeps the input and explains the range (AC-4, tester b89).
    const calls = onWindow.mock.calls.length;
    fireEvent.change(screen.getByTestId('window-month-end-end'), { target: { value: '45' } });
    expect(onWindow.mock.calls.length).toBe(calls);
    expect((screen.getByTestId('window-month-end-end') as HTMLInputElement).value).toBe('45');
    expect(screen.getByText(/piBinding\.window\.daysBeforeEndRange/)).toBeTruthy();
  });

  it('наявне вікно «N днів до кінця» відкривається цим пресетом зі своїми N', () => {
    renderWithQuery(
      <WindowEditor
        value={{ ...MonthEndWindow, startDay: -4, endDay: -9 }}
        tableDefId={40}
        onChange={vi.fn()}
      />,
    );

    expect(presetRadio('monthEnd').checked).toBe(true);
    expect((screen.getByTestId('window-month-end-start') as HTMLInputElement).value).toBe('5');
    expect((screen.getByTestId('window-month-end-end') as HTMLInputElement).value).toBe('10');
  });
});
