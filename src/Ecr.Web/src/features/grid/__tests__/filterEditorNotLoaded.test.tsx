import { MantineProvider } from '@mantine/core';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import type { ColumnDto, TableSliceDto } from '@/api/types';
import { showWarning } from '@/shared/ui/notify';
import { filterEditorPiece } from '../gridPieces';
import { TableQueryBar } from '../TableQueryBar';

// The network of the parts loaded apart from the grid; `reset` - a page where none is loaded yet.
const network = vi.hoisted(() => ({ load: (): Promise<void> => Promise.resolve(), reset: [] as (() => void)[] }));
vi.mock('@/features/grid/lazyPiece', async (importOriginal) => {
  const original = await importOriginal<typeof import('@/features/grid/lazyPiece')>();
  return {
    lazyPiece: <T,>(load: () => Promise<T>, failedKey: string) => {
      const make = () => original.lazyPiece(() => network.load().then(load), failedKey);
      let piece = make();
      network.reset.push(() => { piece = make(); });
      return { preload: () => piece.preload(), now: () => piece.now(), get: () => piece.get() };
    },
  };
});
vi.mock('@/shared/ui/notify', async (importOriginal) => ({ ...(await importOriginal<object>()), showWarning: vi.fn() }));

const table = {
  columns: [{ code: 'NOTE', header: 'NOTE', dataType: 'String', id: 1, ordinal: 0, scale: null, defaultValue: null, displayFormat: null, lookupRegistryDefId: null, unitId: null, unitSymbol: null }] as unknown as ColumnDto[],
  rows: [{ rowKey: 'r1', rowKind: 'Dynamic', label: null, ordinal: 0, isOrphaned: false, rowVersion: 'v', cells: { NOTE: 'a' } }],
  periodKey: 202601, tableInstanceId: 1, cellPermissions: {}, cellConfirmations: {},
} as unknown as TableSliceDto;
const editor = (): Element | null => document.querySelector('[data-tq-editor]');
const pressAdd = (): void => {
  const button = screen.getByRole('button', { name: /grid\.query\.add/ });
  button.focus();
  fireEvent.click(button);
};

beforeEach(() => {
  for (const reset of network.reset) reset();
  vi.mocked(showWarning).mockClear();
  render(
    <MantineProvider>
      <TableQueryBar slice={table} query={{ filters: [], sort: [] }} onChange={vi.fn()} shown={1} total={1} staleCount={0} onRefresh={vi.fn()} onEscape={vi.fn()} context={{}} />
    </MantineProvider>,
  );
});
afterEach(cleanup);

it('pressed before its part has come: the editor opens with it, the focus is in the first field', async () => {
  let arrive = (): void => undefined;
  network.load = () => new Promise<void>((resolve) => { arrive = resolve; });
  pressAdd();
  expect(editor()).toBeNull(); // not an empty box that takes the focus
  arrive();
  await waitFor(() => expect(editor()).not.toBeNull());
  await waitFor(() => expect(editor()?.contains(document.activeElement)).toBe(true));
  expect(document.activeElement?.tagName).toBe('INPUT');
});

it('the person has gone on to a cell before it came: the editor does not open and takes no focus', async () => {
  let arrive = (): void => undefined;
  network.load = () => new Promise<void>((resolve) => { arrive = resolve; });
  pressAdd();
  const cell = document.body.appendChild(document.createElement('input'));
  cell.focus();
  await act(async () => {
    arrive();
    network.load = () => Promise.resolve();
    await filterEditorPiece.get();
  });
  expect(editor()).toBeNull();
  expect(document.activeElement).toBe(cell);
  cell.remove();
  pressAdd();
  await waitFor(() => expect(editor()).not.toBeNull());
});

it('not loaded: said why, and the next press opens it', async () => {
  network.load = () => Promise.reject(new TypeError('Failed to fetch dynamically imported module'));
  pressAdd();
  await waitFor(() => expect(showWarning).toHaveBeenCalledWith(expect.stringContaining('grid.filterNotLoaded')));
  expect(editor()).toBeNull();
  network.load = () => Promise.resolve();
  pressAdd();
  await waitFor(() => expect(editor()).not.toBeNull());
});
