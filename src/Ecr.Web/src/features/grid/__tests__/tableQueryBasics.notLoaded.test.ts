import { expect, it, vi } from 'vitest';
import { loadedTableQueryEngine, loadTableQueryEngine } from '@/features/grid/tableQueryBasics';

const offline = vi.hoisted(() => ({ now: true }));
vi.mock('@/features/grid/tableQuery', async (original) => {
  if (offline.now) throw new TypeError('Failed to fetch dynamically imported module');
  return original();
});

/** ⛔ A kept failure of the engine made «Try again» of the filter bar fail for ever. */
it('the filter engine that was not loaded is loaded by the next attempt', async () => {
  await expect(loadTableQueryEngine()).rejects.toThrow();
  expect(loadedTableQueryEngine()).toBeNull();
  offline.now = false;
  const engine = await loadTableQueryEngine();
  expect(engine.applyQuery).toBeTypeOf('function');
  expect(loadedTableQueryEngine()).toBe(engine);
});
