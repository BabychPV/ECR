import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { createQueryClient } from '@/app/queryClient';
import { EditAssignmentsDrawer } from '@/features/editAssignments/EditAssignmentsDrawer';
import { testTheme } from '@/test/render';
import { assignment, January, mockServer, type Sent, type ServerOptions } from './fixture';

/**
 * D-443 (AN-130): document participants in the drawer — the participant's level and scope, the level in the matrix, owner transfer.
 * The client does not decide rights: «not above one's own level» and role prohibitions are server responses, here only the shape of requests.
 *
 * Mutations: do not pass `level` to `upsertEditAssignment` (EditAssignmentsDrawer `grant`) — «sends level and
 * scope» turns red; show Validate for a non-Write participant (`AssignmentsMatrix`, `handoff &&`) — «a Read participant
 * without a fill cycle» turns red; remove `transferDocumentOwner` from `transfer` — «owner transfer» turns red.
 */

const sent: Sent[] = [];
const Sheets = [
  { code: 'AIR', name: 'Air emissions', tables: [{ tableCode: 'T1', tableNameL10n: { values: { en: 'Boilers' } } }] },
  { code: 'WAT', name: 'Water', tables: [{ tableCode: 'T2', tableNameL10n: { values: { en: 'Wells' } } }] },
];

function show(options: ServerOptions = {}): void {
  sent.length = 0;
  mockServer(sent, options);
  const client = createQueryClient();
  client.setDefaultOptions({ queries: { retry: false } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter initialEntries={['/?panel=edit-assignments']}>
          <EditAssignmentsDrawer documentId={42} sheets={Sheets} />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

beforeEach(() => {
  cleanup();
});
afterEach(() => {
  vi.unstubAllGlobals();
});

async function pickKoval(container: HTMLElement): Promise<void> {
  fireEvent.change(within(container).getByLabelText('⟦editAssign.participant.who⟧'), { target: { value: 'Ko' } });
  fireEvent.click(await within(container).findByRole('button', { name: 'Koval' }));
}

const isUpsert = (s: Sent): boolean => s.method === 'POST' && s.url.endsWith('/edit-assignments');

describe('EditAssignmentsDrawer — учасники документа (D-443)', () => {
  it('«Додати учасника» шле рівень і область без місяця, неексклюзивно', async () => {
    show();
    fireEvent.click(await screen.findByTestId('add-participant'));
    const modal = await screen.findByTestId('participant-modal');

    // Without a user nothing can be issued.
    expect((within(modal).getByRole('button', { name: '⟦editAssign.participant.grant⟧' }) as HTMLButtonElement).disabled).toBe(true);

    await pickKoval(modal);
    fireEvent.click(within(modal).getByRole('radio', { name: '⟦editAssign.level.Approve⟧' }));
    fireEvent.click(within(modal).getByRole('button', { name: '⟦editAssign.participant.grant⟧' }));

    await waitFor(() => expect(sent.some(isUpsert)).toBe(true));
    expect(sent.find(isUpsert)?.body).toEqual({
      slice: { sheetCode: null, tableCode: null, monthNumber: null, periodKey: null },
      recipientUserIds: [11],
      isExclusive: false,
      level: 'Approve',
    });
  });

  it('says that more people fit the name than are given', async () => {
    show({ morePeople: true });
    fireEvent.click(await screen.findByTestId('add-participant'));
    const modal = await screen.findByTestId('participant-modal');
    fireEvent.change(within(modal).getByLabelText('⟦editAssign.participant.who⟧'), { target: { value: 'Ko' } });
    await within(modal).findByRole('button', { name: 'Koval' });

    expect(within(modal).getByRole('note').textContent).toBe('⟦common.shownSoFar (shown=2)⟧ ⟦common.listPartNarrow⟧');
  });

  it('відмову сервера показує в діалозі, діалог лишається', async () => {
    show({ putStatus: 422 });
    fireEvent.click(await screen.findByTestId('add-participant'));
    const modal = await screen.findByTestId('participant-modal');
    await pickKoval(modal);
    fireEvent.click(within(modal).getByRole('button', { name: '⟦editAssign.participant.grant⟧' }));

    expect(await within(modal).findByRole('alert')).toBeDefined();
    expect(screen.getByTestId('participant-modal')).toBeDefined();
  });

  it('у матриці рівень названо словом; учасник Read без циклу заповнення (лише «Зняти»)', async () => {
    const reader = assignment({
      id: 5,
      slice: { sheetCode: 'AIR' },
      status: 'Filled',
      isExclusive: false,
      level: 'Read',
      scope: 'Sheet',
    });
    show({ list: { ownerDisplayName: 'Owner Olena', canManage: true, canReview: true, canTransferOwner: true, assignments: [January, reader] } });

    const levels = await screen.findAllByTestId('assignment-level');
    expect(levels.map((l) => l.getAttribute('data-level')).sort()).toEqual(['Read', 'Write']);
    const row = levels.find((l) => l.getAttribute('data-level') === 'Read')?.closest('tr') as HTMLElement;

    fireEvent.click(within(row).getByRole('button', { name: /editAssign\.rowActions/ }));
    await screen.findByRole('menuitem', { name: '⟦editAssign.remove⟧' });
    expect(screen.queryByRole('menuitem', { name: '⟦editAssign.validate⟧' })).toBeNull();
    expect(screen.queryByRole('menuitem', { name: '⟦editAssign.edit⟧' })).toBeNull();
    expect(screen.queryByRole('menuitem', { name: '⟦editAssign.return⟧' })).toBeNull();
  });

  it('передача власника шле нового власника й називає його в результаті', async () => {
    show();
    fireEvent.click(await screen.findByTestId('transfer-owner'));
    const modal = await screen.findByTestId('owner-transfer-modal');
    await pickKoval(modal);
    fireEvent.click(within(modal).getByRole('button', { name: '⟦editAssign.owner.confirm⟧' }));

    await waitFor(() => expect(sent.some((s) => s.url.endsWith('/owner'))).toBe(true));
    expect(sent.find((s) => s.url.endsWith('/owner'))?.body).toEqual({ newOwnerUserId: 11 });
    await waitFor(() =>
      expect(screen.getByTestId('edit-assignments-live').textContent).toBe('⟦editAssign.done.ownerTransferred (name=Koval)⟧'),
    );
  });

  // PB2-P2-3: the dialog is removed from the tree - without returning, focus fell on BODY. Mutation: remove
  // `participantTrigger.current?.focus()` in EditAssignmentsDrawer - all three cases turn red.
  it.each(['grant', 'escape', 'cancel'] as const)('після закриття діалогу учасника (%s) фокус — на «Додати учасника»', async (how) => {
    show();
    const trigger = await screen.findByTestId('add-participant');
    fireEvent.click(trigger);
    const modal = await screen.findByTestId('participant-modal');
    if (how === 'grant') {
      await pickKoval(modal);
      fireEvent.click(within(modal).getByRole('button', { name: '⟦editAssign.participant.grant⟧' }));
    } else if (how === 'escape') {
      fireEvent.keyDown(within(modal).getByLabelText('⟦editAssign.participant.who⟧'), { key: 'Escape' });
    } else {
      fireEvent.click(within(modal).getByRole('button', { name: '⟦common.cancel⟧' }));
    }

    await waitFor(() => expect(screen.queryByTestId('participant-modal')).toBeNull());
    await waitFor(() => expect(document.activeElement).toBe(screen.getByTestId('add-participant')));
  });

  // PB2-P2-3 (b): the found person's button disappears after the choice - focus must move to the next step, not to BODY.
  // Mutation: remove `window.setTimeout(...)` in `pick` (UserPicker) - both cases turn red.
  it('після вибору людини фокус - на рівні (учасник) і на «Передати» (власник), після «Змінити» - у полі пошуку', async () => {
    show();
    fireEvent.click(await screen.findByTestId('add-participant'));
    const modal = await screen.findByTestId('participant-modal');
    await pickKoval(modal);
    await waitFor(() => expect(document.activeElement).toBe(within(modal).getByRole('radio', { name: '⟦editAssign.level.Read⟧' })));
    fireEvent.click(within(modal).getByRole('button', { name: '⟦editAssign.participant.change⟧' }));
    await waitFor(() => expect(document.activeElement).toBe(within(modal).getByLabelText('⟦editAssign.participant.who⟧')));
    fireEvent.click(within(modal).getByRole('button', { name: '⟦common.cancel⟧' }));
    await waitFor(() => expect(screen.queryByTestId('participant-modal')).toBeNull());

    fireEvent.click(await screen.findByTestId('transfer-owner'));
    const owner = await screen.findByTestId('owner-transfer-modal');
    await pickKoval(owner);
    await waitFor(() => expect(document.activeElement).toBe(within(owner).getByRole('button', { name: '⟦editAssign.owner.confirm⟧' })));
  });

  it('у симуляції — ні «Додати учасника», ні «Передати власність»', async () => {
    show({ simulation: true });
    await screen.findAllByTestId('assignment-level');
    expect(screen.queryByTestId('add-participant')).toBeNull();
    expect(screen.queryByTestId('transfer-owner')).toBeNull();
  });
});
