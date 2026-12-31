import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import { StandInDialog, type StandInFor } from '@/features/standIns/StandInDialog';
import { answer, show, standIn, writes, type Sent } from './fixture';

const Mine: StandInFor = {
  projectId: 7, projectCode: 'NORTH2027', ownerUserId: 1, ownerName: null, today: '2027-03-01', documentCount: 6, canAllowApproval: true,
};

beforeAll(async () => {
  await import('@/shared/dates/DateInputWithStyles');
});
afterEach(() => vi.unstubAllGlobals());

async function choosePerson(): Promise<void> {
  fireEvent.change(await screen.findByLabelText(/standIn\.dialog\.person⟧/), { target: { value: 'Ex' } });
  fireEvent.click(await screen.findByRole('button', { name: 'B. Example' }));
}

async function lastDay(day: string): Promise<void> {
  const field = await screen.findByLabelText('⟦standIn.dialog.lastDay⟧');
  fireEvent.change(field, { target: { value: day } });
  fireEvent.blur(field);
}

const save = (): HTMLButtonElement => screen.getByTestId<HTMLButtonElement>('stand-in-save');

describe('setting a stand-in', () => {
  it('sends the person, the days, all documents and no right to approve, and says first what will happen', async () => {
    const sent: Sent[] = [];
    answer(sent);
    const onClose = vi.fn();
    show(<StandInDialog choices={[Mine]} entries={[]} onClose={onClose} />);
    expect(save().disabled).toBe(true);

    await choosePerson();
    await lastDay('2027-03-12');
    expect((await screen.findByTestId('stand-in-summary')).textContent).toContain('standIn.summary.fill');
    fireEvent.click(save());

    await waitFor(() => expect(onClose).toHaveBeenCalledOnce());
    expect(writes(sent)).toEqual([
      {
        method: 'POST',
        url: '/api/v1/projects/7/stand-ins',
        body: { ownerUserId: 1, standInUserId: 11, firstDay: '2027-03-01', lastDay: '2027-03-12', documentIds: null, mayApprove: false },
      },
    ]);
  });

  it('starts without the right to approve, and another owner takes a set tick away', async () => {
    const sent: Sent[] = [];
    answer(sent);
    const choices = [{ ...Mine, ownerName: 'A. Example' }, { ...Mine, ownerUserId: 2, ownerName: 'D. Example' }];
    show(<StandInDialog choices={choices} entries={[]} onClose={vi.fn()} />);
    const chooseOwner = async (name: string): Promise<void> => {
      fireEvent.click(screen.getByTestId('stand-in-owner'));
      fireEvent.click(await screen.findByRole('option', { name }));
    };
    await chooseOwner('A. Example');
    const tick = await screen.findByRole<HTMLInputElement>('checkbox');
    expect(tick.checked).toBe(false);
    fireEvent.click(tick);
    expect(tick.checked).toBe(true);

    await chooseOwner('D. Example');
    await choosePerson();
    await lastDay('2027-03-12');
    fireEvent.click(save());

    await waitFor(() => expect(writes(sent)).toHaveLength(1));
    expect(writes(sent)[0]?.body).toMatchObject({ ownerUserId: 2, mayApprove: false });
  });

  it('does not ask for people before two characters', async () => {
    const sent: Sent[] = [];
    answer(sent);
    show(<StandInDialog choices={[Mine]} entries={[]} onClose={vi.fn()} />);
    fireEvent.change(await screen.findByLabelText(/standIn\.dialog\.person⟧/), { target: { value: 'E' } });
    await new Promise((resolve) => setTimeout(resolve, 350));

    expect(sent.filter((s) => s.url.includes('candidates'))).toEqual([]);
  });

  it('closes the right to approve with a reason for who may not give it', async () => {
    answer([]);
    show(<StandInDialog choices={[{ ...Mine, ownerName: 'A. Example', canAllowApproval: false }]} entries={[]} onClose={vi.fn()} />);

    expect((await screen.findByRole<HTMLInputElement>('checkbox')).disabled).toBe(true);
    expect(screen.getByText('⟦standIn.dialog.mayApproveClosed (owner=A. Example)⟧')).toBeDefined();
  });

  it('warns of another person on these days and offers the day before', async () => {
    answer([]);
    const other = standIn({ standInDisplayName: 'C. Example', firstDay: '2027-03-10', lastDay: '2027-03-20', state: 'Planned' });
    show(<StandInDialog choices={[Mine]} entries={[other]} onClose={vi.fn()} />);
    await choosePerson();
    await lastDay('2027-03-12');

    const warning = await screen.findByTestId('stand-in-overlap');
    expect(save().disabled).toBe(true);
    fireEvent.click(within(warning).getByRole('button'));

    await waitFor(() => expect(screen.queryByTestId('stand-in-overlap')).toBeNull());
    expect(save().disabled).toBe(false);
  });

  it('does not save a last day before the first', async () => {
    answer([]);
    show(<StandInDialog choices={[Mine]} entries={[]} onClose={vi.fn()} />);
    await choosePerson();
    await lastDay('2027-02-20');

    expect((await screen.findByRole('alert')).textContent).toBe('⟦standIn.dialog.daysWrong⟧');
    expect(save().disabled).toBe(true);
  });

  it('changes an entry with its version, and keeps the dialog open with the refusal', async () => {
    const sent: Sent[] = [];
    answer(sent, { refusal: { status: 409, body: { title: 'Not saved', status: 409, errorCode: 'ECR-DOC-0409' } } });
    const onClose = vi.fn();
    const entry = standIn({ allDocuments: false, documents: [{ id: 42, businessKey: 'NORTH-A' }], mayApprove: true });
    show(<StandInDialog choices={[Mine]} entries={[entry]} entry={entry} onClose={onClose} />);
    await screen.findByLabelText('⟦standIn.dialog.lastDay⟧');
    await lastDay('2027-03-15');
    fireEvent.click(save());

    await waitFor(() => expect(writes(sent)).toHaveLength(1));
    expect(writes(sent)[0]).toEqual({
      method: 'PUT',
      url: '/api/v1/stand-ins/5',
      body: { firstDay: '2027-03-01', lastDay: '2027-03-15', documentIds: [42], mayApprove: true, baseVersion: 'v5' },
    });
    expect(await screen.findByRole('alert')).toBeDefined();
    expect(onClose).not.toHaveBeenCalled();
  });
});
