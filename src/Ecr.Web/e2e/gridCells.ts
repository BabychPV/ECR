import type { Locator } from '@playwright/test';

/**
 * The first cell of the table's own rows. ⛔ Not `revogr-data .rgCell`: the pinned total row is a `revogr-data` of its own and may be drawn before
 * the rows, so `.first()` of that was now and then the cell «Total», which takes no value (run 51366530499).
 */
export const firstDataCell = (grid: Locator): Locator => grid.locator('revogr-data[type="rgRow"] .rgCell').first();
