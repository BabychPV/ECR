import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { StandInTasksSection } from '@/features/jobs/StandInTasksSection';
import { MyStandInsDialog } from '@/features/standIns/MyStandInsDialog';
import { OwnerStandInBanner } from '@/features/standIns/OwnerStandInBanner';
import { StandInDocumentBanner } from '@/features/standIns/StandInDocumentBanner';
import { answer, mine, show, standIn, writes, type Sent } from './fixture';

afterEach(() => vi.unstubAllGlobals());

const Place = { standInId: 5, ownerDisplayName: 'A. Example', lastDay: '2027-03-12' };

describe('where people see a stand-in', () => {
  it('the owner sees who works today and can end it after one question', async () => {
    const sent: Sent[] = [];
    answer(sent, { mine: mine({ forMe: [standIn(), standIn({ id: 6, state: 'Planned' }), standIn({ id: 7, projectId: 8 })] }) });
    show(<OwnerStandInBanner userId={1} projectId={7} />);

    expect(await screen.findAllByTestId('owner-stand-in-banner')).toHaveLength(1);
    fireEvent.click(screen.getByRole('button', { name: '⟦standIn.action.endNow⟧' }));
    expect(writes(sent)).toEqual([]);
    fireEvent.click(await screen.findByTestId('stand-in-end-confirm'));

    await waitFor(() => expect(writes(sent).map((s) => `${s.method} ${s.url}`)).toEqual(['POST /api/v1/stand-ins/5/end']));
  });

  it('an answer of another shape leaves the page as it is, and the tasks say so', async () => {
    const sent: Sent[] = [];
    answer(sent, { mine: { userId: 1 } as never });
    show(
      <>
        <p>the list</p>
        <OwnerStandInBanner userId={1} projectId={null} />
        <StandInTasksSection opened onNavigate={vi.fn()} />
      </>,
    );

    expect(await screen.findByTestId('my-tasks-stand-ins-error')).toBeDefined();
    expect(screen.getByText('the list')).toBeDefined();
    expect(screen.queryByTestId('owner-stand-in-banner')).toBeNull();
  });

  it('the page of the owner says that nobody works now, and still shows who did', async () => {
    answer([], { mine: mine({ forMe: [standIn({ state: 'Ended', canChange: false, canEnd: false })] }) });
    show(<MyStandInsDialog userId={1} onClose={vi.fn()} />);

    expect(await screen.findByText('⟦standIn.nobody⟧')).toBeDefined();
    expect(screen.getByTestId('stand-in-table').textContent).toContain('B. Example');
    expect(screen.queryByRole('button', { name: /standIn\.action\.changeOf/ })).toBeNull();
    expect(screen.getByTestId('my-stand-ins-set')).toBeDefined();
  });

  it('the tasks name the owner and lead to the documents only on the days of the entry', async () => {
    answer([], { mine: mine({ byMe: [standIn(), standIn({ id: 6, ownerDisplayName: 'D. Example', state: 'Planned' })] }) });
    show(<StandInTasksSection opened onNavigate={vi.fn()} />);

    expect((await screen.findByTestId('my-tasks-stand-ins')).textContent).toContain('D. Example');
    expect(screen.getAllByRole('link').map((a) => a.getAttribute('href'))).toEqual(['/documents?projectId=7']);
  });

  it('the tasks say when not all entries are given', async () => {
    answer([], { mine: mine({ byMe: [standIn()], byMePart: { shown: 1, total: null } }) });
    show(<StandInTasksSection opened onNavigate={vi.fn()} />);

    expect((await screen.findByRole('note')).textContent).toContain('1');
  });

  it('the tasks ask nothing while closed', () => {
    const sent: Sent[] = [];
    answer(sent);
    show(<StandInTasksSection opened={false} onNavigate={vi.fn()} />);

    expect(sent).toEqual([]);
  });

  it.each([
    [true, false, true],
    [true, true, false],
    [false, false, false],
  ])('approved sheet %s, may approve %s: the reason is shown %s', (approvedClosed, mayApprove, shown) => {
    show(<StandInDocumentBanner inPlaceOf={{ ...Place, mayApprove }} approvedClosed={approvedClosed} />);

    expect(screen.getByTestId('stand-in-document-banner').textContent).toContain('A. Example');
    expect(screen.queryByTestId('stand-in-approved-closed') !== null).toBe(shown);
  });
});
