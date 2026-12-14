import { afterEach, describe, expect, it, vi } from 'vitest';
import { getCalcSubjectPipeline, getCalcSubjectStream, getCalcSubjectSyncState, listCalcSubjects, streamKeys } from '@/features/calcSubjects/api';
import { isEmptyChain } from '@/features/calcSubjects/streamModel';
import { chainIsEmpty, listStreams, readPipeline, readStream, readSyncState, streamReadKeys } from '../streamReads';

/** Копія читань потоку для маршруту «Джерела» (бюджет D-132) не має розійтися з оригіналом: ті самі ключі й адреси. */
describe('streamReads = calcSubjects/api', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('ключі кешу ті самі', () => {
    expect(streamReadKeys.stream(7)).toEqual(streamKeys.stream(7));
    expect(streamReadKeys.pipeline(7)).toEqual(streamKeys.pipeline(7));
    expect(streamReadKeys.syncState(7)).toEqual(streamKeys.syncState(7));
  });

  it('адреси ті самі', async () => {
    const urls: string[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        urls.push(new URL(String(input), 'http://localhost').pathname);
        return new Response('{"steps":[],"items":[]}', { status: 200, headers: { 'Content-Type': 'application/json' } });
      }),
    );
    await Promise.all([listStreams(), readStream(7), readPipeline(7), readSyncState(7)]);
    await Promise.all([listCalcSubjects(), getCalcSubjectStream(7), getCalcSubjectPipeline(7), getCalcSubjectSyncState(7)]);
    expect(urls.slice(0, 4)).toEqual(urls.slice(4));
  });

  it('порожній ланцюг — як isEmptyChain', () => {
    for (const pipeline of [undefined, { steps: [] }, { steps: [{}] }] as never[]) {
      expect(chainIsEmpty(pipeline)).toBe(isEmptyChain(pipeline));
    }
  });
});
