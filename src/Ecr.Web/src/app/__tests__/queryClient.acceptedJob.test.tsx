import { describe, expect, it, vi } from 'vitest';
import { QueryObserver } from '@tanstack/react-query';
import { createQueryClient } from '@/app/queryClient';
import { MyTasksQueryKey } from '@/features/jobs/myTasksKey';

/** F412: an export started on the document page stood in the open «My tasks» up to half a minute later. */
describe('a job the server has accepted', () => {
  async function readsAfter(answer: unknown): Promise<number> {
    const client = createQueryClient();
    const read = vi.fn(() => Promise.resolve([]));
    const stop = new QueryObserver(client, { queryKey: MyTasksQueryKey, queryFn: read, staleTime: Infinity }).subscribe(() => {});
    await vi.waitFor(() => expect(read).toHaveBeenCalledTimes(1));

    await client.getMutationCache().build(client, { mutationFn: () => Promise.resolve(answer) }).execute(undefined);
    await new Promise((resolve) => setTimeout(resolve, 20));
    stop();
    client.clear();
    return read.mock.calls.length;
  }

  it('is asked for at once by the open list', async () => {
    expect(await readsAfter({ jobId: 'export-1', location: null })).toBe(2);
  });

  it.each([[undefined], [null], ['text'], [{ id: 5 }]])('another answer (%o) asks nothing', async (answer) => {
    expect(await readsAfter(answer)).toBe(1);
  });
});
