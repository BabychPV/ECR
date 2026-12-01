import type { JSX, ReactNode } from 'react';
import { act, renderHook } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { FIRST_SLICE_FALLBACK_MS, useAfterFirstSlice } from '../useAfterFirstSlice';

// Сповіщення спостерігачів react-query йдуть наступним тактом таймера — додатковий крок після очікуваного часу.
function advance(ms: number): void {
  act(() => {
    vi.advanceTimersByTime(ms);
    vi.advanceTimersByTime(1);
  });
}

describe('useAfterFirstSlice — запасний таймер', () => {
  let client: QueryClient;
  const wrapper = ({ children }: { children: ReactNode }): JSX.Element => (
    <QueryClientProvider client={client}>{children}</QueryClientProvider>
  );

  beforeEach(() => {
    vi.useFakeTimers();
    client = new QueryClient();
  });
  afterEach(() => {
    vi.useRealTimers();
    client.clear();
  });

  it('не запускає запит: нічого «у польоті»', () => {
    renderHook(() => useAfterFirstSlice(7, 202601), { wrapper });
    expect(client.isFetching()).toBe(0);
  });

  it('false до таймера, true після запасних 8 с', () => {
    const { result } = renderHook(() => useAfterFirstSlice(7, 202601), { wrapper });
    expect(result.current).toBe(false);
    advance(FIRST_SLICE_FALLBACK_MS - 2);
    expect(result.current).toBe(false);
    advance(1);
    expect(result.current).toBe(true);
  });

  it('true для вже покладеного сіткою значення', () => {
    client.setQueryData(['first-slice', 7, 202601], true);
    const { result } = renderHook(() => useAfterFirstSlice(7, 202601), { wrapper });
    expect(result.current).toBe(true);
  });

  it('новий період — новий ключ: знову false, таймер перезапущено', () => {
    const { result, rerender } = renderHook(({ p }) => useAfterFirstSlice(7, p), {
      wrapper,
      initialProps: { p: 202601 },
    });
    advance(FIRST_SLICE_FALLBACK_MS);
    expect(result.current).toBe(true);
    rerender({ p: 202602 });
    expect(result.current).toBe(false);
    advance(FIRST_SLICE_FALLBACK_MS);
    expect(result.current).toBe(true);
  });
});
