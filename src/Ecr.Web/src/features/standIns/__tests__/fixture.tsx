import type { ReactElement } from 'react';
import { render } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { vi } from 'vitest';
import type { MyStandIns, ProjectStandIns, StandIn } from '@/features/standIns/api';
import { testTheme } from '@/test/render';

export interface Sent {
  readonly method: string;
  readonly url: string;
  readonly body: unknown;
}

export function standIn(over: Partial<StandIn> = {}): StandIn {
  return {
    id: 5, projectId: 7, projectCode: 'NORTH2027', ownerUserId: 1, ownerDisplayName: 'A. Example', standInUserId: 11, standInDisplayName: 'B. Example',
    standInIsActive: true, firstDay: '2027-03-01', lastDay: '2027-03-12', allDocuments: true, documents: [], ownerDocumentCount: 6, mayApprove: false,
    state: 'OnNow', createdByDisplayName: 'A. Example', endedAt: null, endedByDisplayName: null, canChange: true, canEnd: true, version: 'v5', ...over,
  };
}

export function mine(over: Partial<MyStandIns> = {}): MyStandIns {
  return { projects: [{ projectId: 7, projectCode: 'NORTH2027', today: '2027-03-01', documentCount: 6 }], forMe: [], byMe: [], part: null, byMePart: null, ...over };
}

export interface Answers {
  readonly mine?: MyStandIns | undefined;
  readonly project?: ProjectStandIns | undefined;
  /** The answer to a change; without it - the entry. */
  readonly refusal?: { readonly status: number; readonly body: unknown } | undefined;
}

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

export function answer(sent: Sent[], answers: Answers = {}): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = String(init?.method ?? 'GET');
      sent.push({ method, url, body: init?.body == null ? undefined : JSON.parse(String(init.body)) });
      if (method !== 'GET') {
        return answers.refusal === undefined ? json(standIn()) : json(answers.refusal.body, answers.refusal.status);
      }
      if (url.includes('/stand-ins/candidates')) return json({ items: [{ userId: 11, displayName: 'B. Example' }], part: null });
      if (url.includes('/me/stand-ins')) return json(answers.mine ?? mine());
      if (url.includes('/stand-ins')) return json(answers.project);
      if (url.includes('/api/v1/documents')) {
        return json({ items: [{ id: 42, businessKey: 'NORTH-A' }, { id: 43, businessKey: 'NORTH-B' }], nextCursor: null, totalCount: 2 });
      }

      return json({});
    }),
  );
}

export function show(element: ReactElement): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <MemoryRouter>{element}</MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

export const writes = (sent: readonly Sent[]): readonly Sent[] => sent.filter((s) => s.method !== 'GET');
