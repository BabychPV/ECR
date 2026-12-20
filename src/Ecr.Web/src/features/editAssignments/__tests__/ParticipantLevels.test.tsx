import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider } from '@tanstack/react-query';
import { createQueryClient } from '@/app/queryClient';
import { ParticipantModal } from '@/features/editAssignments/ParticipantDialogs';
import { testTheme } from '@/test/render';

/**
 * P2 10.11 (live screenshot from a person, ru): in the dialog «Добавить участника документа» access levels stood in a
 * `SegmentedControl` — four equal segments across the dialog width, and the fourth label «Заполнение, подача и согласование»
 * was cut to «Заполнение» (looked like a duplicate of Write). Now — a vertical list of radios (KIT.md §6.3).
 *
 * jsdom does not measure width, so «fits in the dialog» is proven by e2e `participantLevelsFit.spec.ts` (ru/kz, rect). Here —
 * structure and keyboard: the group is named by a label, each level is a separate radio row with the FULL label, arrows
 * inside the group switch the level, Tab leaves the group in one step.
 */

const Levels = ['Read', 'Write', 'Submit', 'Approve'] as const;

function show(): void {
  const client = createQueryClient();
  client.setDefaultOptions({ queries: { retry: false } });
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <ParticipantModal opened documentId={42} sheets={[]} isPending={false} error={null} onSubmit={() => undefined} onClose={() => undefined} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const checked = (el: HTMLElement): boolean => (el as HTMLInputElement).checked;

beforeEach(() => {
  cleanup();
  // user-event walks radios with arrows via `CSS.escape`, which jsdom does not have.
  if (typeof globalThis.CSS?.escape !== 'function') {
    vi.stubGlobal('CSS', { ...(globalThis.CSS ?? {}), escape: (value: string) => value.replace(/["\\]/g, '\\$&') });
  }
});
afterEach(() => {
  vi.unstubAllGlobals();
});

describe('ParticipantModal — рівні доступу (P2 10.11)', () => {
  it('чотири рівні — окремі радіо з повним підписом у групі, названій «Рівень доступу»; не сегменти', async () => {
    show();
    const modal = await screen.findByTestId('participant-modal');
    const group = within(modal).getByRole('radiogroup', { name: '⟦editAssign.participant.level⟧' });

    const radios = within(group).getAllByRole('radio');
    expect(radios.map((r) => r.getAttribute('value'))).toEqual([...Levels]);
    for (const level of Levels) {
      const radio = within(group).getByRole('radio', { name: `⟦editAssign.level.${level}⟧` });
      // The label is the visible text of this radio's label in full, not a cut segment.
      const label = modal.querySelector(`label[for="${radio.id}"]`);
      expect(label?.textContent).toBe(`⟦editAssign.level.${level}⟧`);
    }
    // The cause of the defect — equal segments across the dialog width; there must be no segments here.
    expect(modal.querySelector('.mantine-SegmentedControl-root')).toBeNull();
    expect(checked(within(group).getByRole('radio', { name: '⟦editAssign.level.Read⟧' }))).toBe(true);
  });

  it('клавіатура: стрілки перемикають рівень у групі, Tab виходить із групи одним кроком', async () => {
    const user = userEvent.setup();
    show();
    const modal = await screen.findByTestId('participant-modal');
    const group = within(modal).getByRole('radiogroup', { name: '⟦editAssign.participant.level⟧' });
    const radio = (level: (typeof Levels)[number]): HTMLElement => within(group).getByRole('radio', { name: `⟦editAssign.level.${level}⟧` });

    radio('Read').focus();
    await user.keyboard('{ArrowDown}');
    expect(checked(radio('Write'))).toBe(true);
    expect(document.activeElement).toBe(radio('Write'));
    await user.keyboard('{ArrowDown}{ArrowDown}');
    expect(checked(radio('Approve'))).toBe(true);
    await user.keyboard('{ArrowUp}');
    expect(checked(radio('Submit'))).toBe(true);

    // One Tab stop per group: the next Tab is already outside the radios (the «Sheet» field).
    await user.tab();
    expect(document.activeElement?.getAttribute('type')).not.toBe('radio');
    expect(group.contains(document.activeElement)).toBe(false);
  });
});
