import type { JSX } from 'react';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { TestProviders } from '@/test/render';
import type { DatasetSpec } from '../draftModel';
import { MappingMatrix } from '../MappingMatrix';

/**
 * F288: the matrix of a dataset with hundreds of columns was drawn in one piece and held the headings of the page back for seconds. The rows come in
 * parts; what stands on the page in between says how many are there.
 */
const said = vi.hoisted(() => ({ parts: [] as unknown[] }));

vi.mock('@/shared/i18n', async (importOriginal) => {
  const actual = await importOriginal<typeof import('@/shared/i18n')>();
  return {
    ...actual,
    t: (key: string, params?: Record<string, string | number>) => {
      if (key === 'reportDatasets.matrix.rowsComing') said.parts.push(params);
      return actual.t(key, params);
    },
  };
});

const spec = (columns: number): DatasetSpec =>
  ({
    code: 'D', name: { en: 'D' }, consumer: null,
    columns: Array.from({ length: columns }, (_, i) => ({ code: `C${String(i + 1)}`, kind: 'Number' })),
    sources: [{ shape: 'Wide', templateCode: 'T', sheetCode: 'S', tableCode: 'W', label: null, map: {} }],
  }) as unknown as DatasetSpec;

const noop = (): void => undefined;
const onUpdate = vi.fn();

function Matrix({ columns, readOnly = false }: { readonly columns: number; readonly readOnly?: boolean }): JSX.Element {
  return (
    <TestProviders>
      <MappingMatrix
        spec={spec(columns)} selected={null} readOnly={readOnly} onSelect={noop} onAddColumn={noop} onUpdateColumn={onUpdate}
        onRemoveColumn={noop} onMoveColumn={noop}
      />
    </TestProviders>
  );
}

beforeEach(() => {
  said.parts = [];
  onUpdate.mockClear();
});
afterEach(cleanup);

const cells = (): number => document.querySelectorAll('[data-matrix-cell]').length;

describe('the matrix of a wide dataset', () => {
  it('comes in parts, says how many rows are there, and ends with all of them', async () => {
    render(<Matrix columns={60} />);
    expect(cells()).toBe(24);
    expect(screen.getByText(/rowsComing/)).toBeTruthy();

    await waitFor(() => expect(cells()).toBe(60));
    expect(said.parts).toEqual([{ drawn: 24, total: 60 }, { drawn: 48, total: 60 }]);
    expect(document.querySelector('[data-matrix-rest]')).toBeNull();
  });

  it('a small one is there at once, and a column added to a drawn one too', () => {
    const { rerender } = render(<Matrix columns={24} />);
    rerender(<Matrix columns={30} />);

    expect(said.parts).toEqual([]);
    expect(cells()).toBe(30);
  });

  it('the type of a column is changed in its row; a reader sees it as text', () => {
    const { unmount } = render(<Matrix columns={2} />);
    fireEvent.change(screen.getByRole('combobox', { name: /matrix\.kindOf.*C2/ }), { target: { value: 'Date' } });
    expect(onUpdate).toHaveBeenCalledWith('C2', { kind: 'Date' });
    unmount();

    render(<Matrix columns={2} readOnly />);
    expect(screen.queryByRole('combobox')).toBeNull();
    expect(screen.getAllByText('Number')).toHaveLength(2);
  });
});
