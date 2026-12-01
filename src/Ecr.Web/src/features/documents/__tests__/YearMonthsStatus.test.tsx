import { describe, it, expect, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { monthsByState, YearMonthsStatus } from '../YearMonthsStatus';

/** ✎ submitted-months AC-2: рядок стану річного аркуша називає місяці за станами. */

// Тестовий t показує ключі; тут потрібні справжні слова станів (en-каталог: status.sheet.*).
vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string) => (key.startsWith('status.sheet.') ? key.slice('status.sheet.'.length) : key),
}));

const month = (n: number, status: string) => ({ periodKey: 202600 + n, status });

const Live = [
  ...[1, 2, 3, 4, 5, 6].map((n) => month(n, 'Submitted')),
  month(7, 'Draft'),
  month(8, 'Draft'),
  month(9, 'Rejected'),
  ...[10, 11, 12].map((n) => month(n, 'Draft')),
];

describe('monthsByState', () => {
  it('Submitted: січень–червень · Rejected: вересень · Draft: решта (діапазони, порядок станів)', () => {
    expect(monthsByState(Live).map((group) => group.text)).toEqual([
      'Submitted: January–June',
      'Rejected: September',
      'Draft: July–August, October–December',
    ]);
  });

  it('порожній вхід — порожній перелік', () => {
    expect(monthsByState([])).toEqual([]);
  });
});

describe('YearMonthsStatus', () => {
  it('один рядок із усіма станами, а не один якір', () => {
    render(
      <MantineProvider>
        <YearMonthsStatus months={Live} />
      </MantineProvider>,
    );

    const line = screen.getByTestId('year-months-status');
    expect(line.textContent).toBe('Submitted: January–June · Rejected: September · Draft: July–August, October–December');
    expect(line.getAttribute('data-year-months-states')).toBe('Submitted,Rejected,Draft');
  });

  it('місяців ще немає — нічого не показує (без вигаданого стану)', () => {
    const { container } = render(
      <MantineProvider>
        <YearMonthsStatus months={[]} />
      </MantineProvider>,
    );

    expect(container.querySelector('[data-testid="year-months-status"]')).toBeNull();
  });
});


