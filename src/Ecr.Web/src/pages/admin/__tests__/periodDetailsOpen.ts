import { vi } from 'vitest';

/**
 * The months table on the Periods tab sits in a collapsed "Details" (memory — `ecr.note.periods-details.<user>`).
 * Tests of rows and actions on them start from the person's expanded choice, regardless of which user.
 */
export function openPeriodDetails(): void {
  const real = Storage.prototype.getItem;
  vi.spyOn(Storage.prototype, 'getItem').mockImplementation(function (this: Storage, key: string) {
    return key.startsWith('ecr.note.periods-details.') ? '0' : real.call(this, key);
  });
}
