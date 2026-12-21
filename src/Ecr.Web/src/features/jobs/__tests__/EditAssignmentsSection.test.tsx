import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { testTheme } from '@/test/render';
import { EditAssignmentsSection } from '@/features/jobs/EditAssignmentsSection';
import { editAssignmentHref, pendingEditAssignmentCount } from '@/features/editAssignments/model';
import type { MyEditAssignmentsView } from '@/features/editAssignments/types';
import { myAssignment } from '@/features/editAssignments/__tests__/fixture';

/**
 * Transfer sections in "My tasks" (EA-5c): a mock of `GET /api/v1/me/edit-assignments` on the contract from DESIGN-OWNER-EDIT-GRANTS.
 * Mutation: remove the display of `returnReason` or `?panel=edit-assignments` for validation - the corresponding tests go red.
 */

const calls: string[] = [];

const payload: MyEditAssignmentsView = {
  assignedToMe: [
    myAssignment({ assignmentId: 1, documentId: 11, documentKey: 'AIR-2026-01', month: 1, note: 'due 5th' }),
    myAssignment({
      assignmentId: 2,
      documentId: 12,
      documentKey: 'AIR-2026-02',
      month: 2,
      status: 'Returned',
      returnReason: '<b>Fix</b> units',
    }),
  ],
  awaitingMyValidation: [
    myAssignment({
      assignmentId: 3,
      documentId: 13,
      documentKey: 'AIR-2026-03',
      month: 3,
      status: 'Filled',
      statusChangedAt: '2026-10-07T09:30:00Z',
    }),
  ],
};

function show(body: unknown, status = 200, onNavigate?: () => void): void {
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input instanceof URL ? input.pathname + input.search : input.url;
      calls.push(url);

      return Promise.resolve(
        new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } }),
      );
    }),
  );
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>
          <EditAssignmentsSection opened onNavigate={onNavigate} />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  cleanup();
  calls.length = 0;
  vi.unstubAllGlobals();
});

describe('EditAssignmentsSection', () => {
  it('«Assigned to me»: рядки з коментарем повернення (екранованим) і переходом у документ', async () => {
    show(payload);

    const section = await screen.findByTestId('my-tasks-assigned');
    expect(section.textContent).toContain('AIR-2026-01');
    expect(section.textContent).toContain('January');
    expect(section.textContent).toContain('due 5th');

    const reason = screen.getByTestId('edit-assignment-return-reason');
    expect(reason.textContent).toContain('<b>Fix</b> units');
    expect(reason.querySelector('b')).toBeNull();

    const links = section.querySelectorAll('a[data-action="open"]');
    expect(Array.from(links).map((a) => a.getAttribute('href'))).toEqual(['/documents/11', '/documents/12']);
    expect(section.querySelector('a[data-action="validate"]')).toBeNull();
    expect(calls).toEqual(['/api/v1/me/edit-assignments']);
  });

  it('прострочене: позначка текстом, строк і хто передав; посилання «Open» немає (документ уже закритий), рядок рахується', async () => {
    const overdue: MyEditAssignmentsView = {
      assignedToMe: [
        myAssignment({ assignmentId: 8, documentId: 18, isOverdue: true, expiresAt: '2026-10-07T09:30:00Z' }),
        myAssignment({ assignmentId: 9, documentId: 19, expiresAt: '2099-10-07T09:30:00Z' }),
      ],
      awaitingMyValidation: [],
    };
    show(overdue);

    const section = await screen.findByTestId('my-tasks-assigned');
    expect(screen.getByTestId('edit-assignment-overdue').textContent).toContain('Overdue');
    expect(screen.getByTestId('edit-assignment-overdue-text').textContent).toContain('Owner Olena');
    expect(Array.from(section.querySelectorAll('a[data-action="open"]')).map((a) => a.getAttribute('href'))).toEqual(['/documents/19']);
    expect(pendingEditAssignmentCount(overdue)).toBe(2);
  });

  it('«Awaiting my validation»: Open і Validate… ведуть у шторку передач документа', async () => {
    show(payload);

    const section = await screen.findByTestId('my-tasks-validation');
    expect(section.textContent).toContain('AIR-2026-03');
    expect(section.querySelector('a[data-action="open"]')?.getAttribute('href')).toBe('/documents/13');
    expect(section.querySelector('a[data-action="validate"]')?.getAttribute('href')).toBe(
      '/documents/13?panel=edit-assignments',
    );
  });

  it('клік Open і Validate… викликає onNavigate (шухляда закривається при переході)', async () => {
    const onNavigate = vi.fn();
    show(payload, 200, onNavigate);

    const section = await screen.findByTestId('my-tasks-validation');
    fireEvent.click(section.querySelector('a[data-action=\"open\"]') as HTMLElement);
    fireEvent.click(section.querySelector('a[data-action=\"validate\"]') as HTMLElement);
    fireEvent.click((await screen.findByTestId('my-tasks-assigned')).querySelector('a[data-action=\"open\"]') as HTMLElement);

    expect(onNavigate).toHaveBeenCalledTimes(3);
  });

  it('порожні відповіді мовчать, без секцій', async () => {
    show({ assignedToMe: [], awaitingMyValidation: [] });

    await waitFor(() => expect(calls).toHaveLength(1));
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(screen.queryByTestId('my-tasks-assigned')).toBeNull();
    expect(screen.queryByTestId('my-tasks-validation')).toBeNull();
    expect(screen.queryByTestId('my-tasks-edit-error')).toBeNull();
  });

  it.each([404, 403])('%i - тихий порожній стан: без помилки й без секцій (передач на стенді ще немає)', async (status) => {
    show({ code: 'ECR-DOC-0404' }, status);

    await waitFor(() => expect(calls).toHaveLength(1));
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(screen.queryByTestId('my-tasks-edit-error')).toBeNull();
    expect(screen.queryByTestId('my-tasks-assigned')).toBeNull();
    expect(screen.queryByTestId('my-tasks-validation')).toBeNull();
  });

  it('відмова видима, з повтором', async () => {
    show({ code: 'ECR-SYS-0500' }, 500);

    const error = await screen.findByTestId('my-tasks-edit-error');
    const retry = error.querySelector('button');
    expect(retry).not.toBeNull();
    fireEvent.click(retry as HTMLElement);
    await waitFor(() => expect(calls.length).toBeGreaterThanOrEqual(2));
  });
});

describe('editAssignments helpers', () => {
  it('рахує обидві секції; undefined - нуль', () => {
    expect(pendingEditAssignmentCount(payload)).toBe(3);
    expect(pendingEditAssignmentCount(undefined)).toBe(0);
  });

  it('href: валідація відкриває шторку, відкриття - лише документ', () => {
    expect(editAssignmentHref(5, true)).toBe('/documents/5?panel=edit-assignments');
    expect(editAssignmentHref(5, false)).toBe('/documents/5');
  });
});
