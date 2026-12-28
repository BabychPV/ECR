import { describe, expect, it } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { ViewsWithoutNames } from '@/pages/admin/ViewsWithoutNames';

const show = (data: Record<string, unknown>): void => {
  render(
    <MantineProvider>
      <ViewsWithoutNames data={data} />
    </MantineProvider>,
  );
};
const lines = (): (string | null)[] => screen.queryAllByRole('listitem').map((line) => line.textContent);

/** F289: twenty-five technical names in one paragraph; now their number, a short list, and the rest on request. */
describe('report views without some names', () => {
  it('says how many there are and lists the first ones; the rest on request', () => {
    show({ viewsWithoutNames: ['A', 'B', 'C', 'D', 'E'].map((code, i) => ({ view: `rpt.v_${code}`, names: i + 1 })) });

    expect(screen.getByText('⟦health.reportviews.withoutNames (count=5)⟧')).toBeTruthy();
    expect(lines()).toHaveLength(3);
    expect(lines()[0]).toBe('rpt.v_A — ⟦health.reportviews.namesMissing (count=1)⟧');

    fireEvent.click(screen.getByRole('button', { name: /showAll/ }));
    expect(lines()).toHaveLength(5);
    fireEvent.click(screen.getByRole('button', { name: /showFew/ }));
    expect(lines()).toHaveLength(3);
  });

  it('a few need no button, and an answer without the list draws nothing', () => {
    show({ viewsWithoutNames: [{ view: 'rpt.v_A', names: 2 }] });
    expect(lines()).toHaveLength(1);
    expect(screen.queryByRole('button')).toBeNull();
  });

  it.each([{}, { viewsWithoutNames: [] }, { viewsWithoutNames: 'x' }])('nothing for %j', (data) => {
    show(data);
    expect(lines()).toHaveLength(0);
    expect(screen.queryByText(/health\./)).toBeNull();
  });
});
