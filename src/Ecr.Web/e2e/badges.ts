import { expect, type Locator } from '@playwright/test';

/** No badge hides a part of its text behind an ellipsis. */
export async function whole(badges: Locator, where: string): Promise<void> {
  const cut = await badges.evaluateAll((elements) =>
    elements
      .filter((element) => {
        const label = element.querySelector('.mantine-Badge-label') ?? element;

        return label.scrollWidth - label.clientWidth > 1 || label.getBoundingClientRect().right > element.getBoundingClientRect().right + 1;
      })
      .map((element) => element.textContent ?? ''),
  );
  expect.soft(cut, `${where}: cut badges`).toEqual([]);
}

/** A world without a table. */
export const Empty = { columns: [], rows: [] };
/** A person who sees sources, jobs and the approval queue. */
export const user = (language: string): Record<string, unknown> => ({
  userId: 1, userName: 'stand', displayName: 'Stand User', language, denies: [], grants: {}, mustChangePassword: false, isSimulation: false, simulatedForUserId: null,
  permissions: ['Document.View', 'Document.Approve', 'Calculation.Recalculate', 'Integration.View', 'Integration.Manage', 'Integration.EditSchedule', 'Integration.RunManually'],
});
