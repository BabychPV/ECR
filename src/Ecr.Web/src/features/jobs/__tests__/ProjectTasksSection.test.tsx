import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { testTheme } from '@/test/render';
import { ProjectTasksSection } from '@/features/jobs/ProjectTasksSection';
import type { ProjectTaskItem } from '@/features/jobs/useProjectTasks';

/**
 * ✎ project-window (stage 6, §9 item 5): the «Завдання проєктів» block: mock of `GET /api/v1/me/project-tasks` per the contract schema.
 * Mutations: an activation link not to `/lifecycle`, a source link without `panel=subject-…`, the cursor missing from the request for
 * the next page, archiving counters swapped: the tests go red.
 */

const calls: string[] = [];

function item(over: Partial<ProjectTaskItem>): ProjectTaskItem {
  return {
    kind: 'ActivateProject',
    projectId: 21,
    projectCode: 'AIR-2027',
    year: 2027,
    returned: 0,
    submittedNotApproved: 0,
    streams: 0,
    calcSubjectId: null,
    calcSubjectCode: null,
    ...over,
  } as ProjectTaskItem;
}

function show(respond: (url: string) => { status: number; body: unknown }, onNavigate?: () => void): void {
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      const url = typeof input === 'string' ? input : input instanceof URL ? input.pathname + input.search : input.url;
      calls.push(url);
      const { status, body } = respond(url);

      return Promise.resolve(
        new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } }),
      );
    }),
  );
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>
          <ProjectTasksSection opened {...(onNavigate === undefined ? {} : { onNavigate })} />
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

async function card(kind: string, projectId: number): Promise<HTMLElement> {
  return waitFor(() => {
    const el = document.querySelector(`[data-project-task="${kind}"][data-project-task-project="${String(projectId)}"]`);
    expect(el).not.toBeNull();

    return el as HTMLElement;
  });
}

function link(el: HTMLElement): string | null {
  return el.querySelector('a[data-action="open-project-task"]')?.getAttribute('href') ?? null;
}

afterEach(() => {
  cleanup();
  calls.length = 0;
  vi.unstubAllGlobals();
});

describe('ProjectTasksSection', () => {
  it('три види: назва з роком, деталі й посилання на потрібну сторінку', async () => {
    show(() => ({
      status: 200,
      body: {
        items: [
          item({}),
          item({ kind: 'ArchiveSheets', projectId: 30, projectCode: 'AIR-2026', year: 2026, returned: 4, submittedNotApproved: 2 }),
          item({ kind: 'AssignYearSource', projectId: 40, streams: 1, calcSubjectId: 501, calcSubjectCode: 'FLR-1' }),
          item({ kind: 'AssignYearSource', projectId: 41, streams: 3 }),
        ],
        nextCursor: null,
      },
    }));

    const activate = await card('ActivateProject', 21);
    expect(activate.textContent).toContain('⟦myTasks.projectTasks.activate (year=2027)⟧');
    expect(activate.textContent).toContain('AIR-2027 · 2027');
    expect(link(activate)).toBe('/projects/21/lifecycle');

    const archive = await card('ArchiveSheets', 30);
    expect(archive.textContent).toContain('⟦myTasks.projectTasks.archiveCounts (returned=4, submitted=2)⟧');
    expect(link(archive)).toBe('/projects/30/lifecycle');

    const single = await card('AssignYearSource', 40);
    expect(single.textContent).toContain('⟦myTasks.projectTasks.sourceStream (stream=FLR-1)⟧');
    expect(link(single)).toBe('/admin/external-calculations?panel=subject-501');

    const many = await card('AssignYearSource', 41);
    expect(many.textContent).toContain('⟦myTasks.projectTasks.sourceStreams (count=3)⟧');
    expect(link(many)).toBe('/admin/external-calculations');

    expect(screen.getByTestId('my-tasks-projects').textContent).toContain('4');
    expect(calls[0]).toBe('/api/v1/me/project-tasks?limit=50');
  });

  it('проєкт-джерело без наступника (§7.7): назва з новим роком, проєкт-джерело в деталях, посилання як у джерела', async () => {
    show(() => ({
      status: 200,
      body: {
        items: [
          item({ kind: 'SourceProjectNoSuccessor', projectId: 50, projectCode: 'AIR-2026', streams: 1, calcSubjectId: 501, calcSubjectCode: 'FLR-1' }),
          item({ kind: 'SourceProjectNoSuccessor', projectId: 51, projectCode: 'GAS-2026', streams: 2 }),
        ],
        nextCursor: null,
      },
    }));

    const single = await card('SourceProjectNoSuccessor', 50);
    expect(single.textContent).toContain('⟦myTasks.projectTasks.noSuccessor (year=2027)⟧');
    expect(single.textContent).toContain('⟦myTasks.projectTasks.noSuccessorStream (project=AIR-2026, stream=FLR-1)⟧');
    expect(link(single)).toBe('/admin/external-calculations?panel=subject-501');

    const many = await card('SourceProjectNoSuccessor', 51);
    expect(many.textContent).toContain('⟦myTasks.projectTasks.noSuccessorStreams (project=GAS-2026, count=2)⟧');
    expect(link(many)).toBe('/admin/external-calculations');
  });

  it('порожньо - блоку немає; відмова - видима з повтором', async () => {
    show(() => ({ status: 200, body: { items: [], nextCursor: null } }));
    await waitFor(() => expect(calls).toHaveLength(1));
    expect(screen.queryByTestId('my-tasks-projects')).toBeNull();
    cleanup();

    show(() => ({ status: 500, body: { title: 'boom' } }));
    expect(await screen.findByTestId('my-tasks-projects-error')).toBeTruthy();
  });

  it('«Показати ще» передає курсор; перехід закриває шухляду', async () => {
    const onNavigate = vi.fn();
    show(
      (url) =>
        url.includes('cursor=')
          ? { status: 200, body: { items: [item({ projectId: 22 })], nextCursor: null } }
          : { status: 200, body: { items: [item({})], nextCursor: '1.21' } },
      onNavigate,
    );

    const more = await screen.findByTestId('my-tasks-projects-more');
    expect(screen.getByTestId('my-tasks-projects').textContent).toContain('1+');
    fireEvent.click(more);
    await card('ActivateProject', 22);
    expect(calls.some((url) => url.endsWith('&cursor=1.21'))).toBe(true);

    const first = await card('ActivateProject', 21);
    const anchor = first.querySelector('a[data-action="open-project-task"]');
    expect(anchor).not.toBeNull();
    fireEvent.click(anchor as Element);
    expect(onNavigate).toHaveBeenCalledTimes(1);
  });
});
