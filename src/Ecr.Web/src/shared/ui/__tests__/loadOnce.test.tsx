import { act, renderHook, waitFor } from '@testing-library/react';
import { afterEach, expect, it, vi } from 'vitest';
import { onPartFailureClaimed } from '../partFailures';
import { loadOnce, useLoadedOnce } from '../loadOnce';

let forget: () => void = () => undefined;
afterEach(() => forget());

const offline = new TypeError('Failed to fetch dynamically imported module');

it('fails once, then loads: the failure is not kept, what has come is', async () => {
  const read = vi.fn<() => Promise<string>>().mockRejectedValueOnce(offline).mockResolvedValue('engine');
  const piece = loadOnce(read);
  await expect(Promise.all([piece.load(), piece.load()])).rejects.toBe(offline);
  expect(read, 'one request for all who ask at the same time').toHaveBeenCalledTimes(1);
  expect(piece.now()).toBeNull();

  await expect(piece.load()).resolves.toBe('engine');
  await piece.load();
  expect(piece.now()).toBe('engine');
  expect(read).toHaveBeenCalledTimes(2);
});

it('a component that needs it tries twice, and gets it also when somebody else has loaded it', async () => {
  const read = vi.fn<() => Promise<string>>().mockRejectedValue(offline);
  const claimed = vi.fn();
  forget = onPartFailureClaimed(claimed);
  const piece = loadOnce(read);
  const { result } = renderHook(() => useLoadedOnce(piece, true));
  await waitFor(() => expect(read).toHaveBeenCalledTimes(2));
  expect(claimed, 'the second failure is left to the page').toHaveBeenCalledTimes(1);
  expect(result.current).toBeNull();

  read.mockResolvedValue('engine');
  await act(async () => void (await piece.load()));
  expect(result.current).toBe('engine');
});

it('a component that does not need it neither loads it nor is drawn again for it', async () => {
  const read = vi.fn(async () => 'engine');
  const piece = loadOnce(read);
  const drawn = vi.fn();
  const { result, rerender } = renderHook(({ needed }) => { drawn(); return useLoadedOnce(piece, needed); }, { initialProps: { needed: false } });
  expect(read).not.toHaveBeenCalled();
  await act(async () => void (await piece.load()));
  expect(drawn).toHaveBeenCalledTimes(1);

  rerender({ needed: true });
  expect(result.current).toBe('engine');
  expect(drawn).toHaveBeenCalledTimes(2);
});
