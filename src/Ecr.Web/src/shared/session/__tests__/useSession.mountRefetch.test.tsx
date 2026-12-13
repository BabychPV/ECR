import { renderHook, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { ReactNode } from 'react';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { apiFetch } from '@/api/client';
import type { CurrentUserDto } from '@/api/types';
import { useSession } from '../useSession';

vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: vi.fn(),
}));

/**
 * ✎ fx-b48-meds AC-1 (тестер b48, live): коміт комірки слав `GET /me`, бо діалог/панель, що змонтувалась після правки, брала
 * профіль заново (`staleTime: 0` на 74 споживачах). Профіль, прочитаний щойно, повторно за кілька секунд не читається.
 *
 * ⛔ Мутаційний доказ: поверни `staleTime: 0` у `useSession` — тест падає.
 */
const me = { userId: 7, permissions: [] } as unknown as CurrentUserDto;

function wrapper(client: QueryClient) {
  return ({ children }: { children: ReactNode }) => <QueryClientProvider client={client}>{children}</QueryClientProvider>;
}

describe('useSession: свіжий профіль не перечитується при монтуванні наступного споживача', () => {
  beforeEach(() => vi.mocked(apiFetch).mockReset());

  it('другий споживач одразу після першого — один запит /me', async () => {
    vi.mocked(apiFetch).mockResolvedValue(me);
    const client = new QueryClient();
    const first = renderHook(() => useSession(), { wrapper: wrapper(client) });
    await waitFor(() => expect(first.result.current.data?.userId).toBe(7));

    const second = renderHook(() => useSession(), { wrapper: wrapper(client) });
    await waitFor(() => expect(second.result.current.data?.userId).toBe(7));
    await new Promise((resolve) => setTimeout(resolve, 50));

    expect(apiFetch).toHaveBeenCalledTimes(1);
  });
});
