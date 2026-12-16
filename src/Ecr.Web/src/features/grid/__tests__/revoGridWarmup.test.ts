import { describe, expect, it } from 'vitest';
import { revoGridWarmupChunkCount, warmRevoGridChunks } from '../revoGridWarmup';

/**
 * debts-1216 (#2): прогрів чанків RevoGrid знаходить усі чотири модулі першого показу сітки. Оновлення пакета, що
 * перейменує файли, інакше мовчки вимкнуло б прогрів (перелік glob порожній) — тут це червоне.
 */
describe('revoGridWarmup', () => {
  it('знаходить чотири модулі сітки першого показу', () => {
    expect(revoGridWarmupChunkCount).toBe(4);
  });

  it('прогрів не кидає і повторний виклик нічого не робить', () => {
    expect(() => {
      warmRevoGridChunks();
      warmRevoGridChunks();
    }).not.toThrow();
  });
});
