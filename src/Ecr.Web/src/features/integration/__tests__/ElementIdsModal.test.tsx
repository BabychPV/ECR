import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { TestProviders } from '@/test/render';
import { ElementIdsModal } from '@/features/integration/ElementIdsModal';

/**
 * ✎ all1217-pi-data-flow (AC-0): два «1300-EDV-001» — рядок «кілька елементів» з переліком кандидатів (повні шляхи), вибір
 * → `PUT /sources/{id}/element-id` з обраним ID; «Зберегти ID» — `apply=true`.
 *
 * Мутації: (U1) `ChooseElement` не показується для `Ambiguous` → червоніє «перелік кандидатів»; (U2) `elementId`
 * у тілі PUT замінити першим кандидатом → червоніє «обраний ID».
 */
const dryReport = JSON.stringify({
  dataSourceId: 3,
  applied: false,
  items: [
    {
      sourceEntityId: 11,
      code: '1300-EDV-001|Flow',
      elementName: '1300-EDV-001',
      from: 'Unresolved',
      to: 'Ambiguous',
      elementId: null,
      reason: 'ambiguous',
      candidates: [
        { elementId: 'id-a', paths: ['\\Flaring\\North\\1300-EDV-001'] },
        { elementId: 'id-b', paths: ['\\Flaring\\South\\1300-EDV-001'] },
      ],
    },
    {
      sourceEntityId: 12,
      code: '0001|Name_En',
      elementName: '0001',
      from: 'Unresolved',
      to: 'Resolved',
      elementId: 'id-u',
      reason: 'unique',
      candidates: [],
    },
  ],
});

let calls: { method: string; url: string; body?: string | undefined }[] = [];

function stub(): void {
  calls = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      calls.push({ method: init?.method ?? 'GET', url: String(input), body: typeof init?.body === 'string' ? init.body : undefined });
      const body = String(input).includes('/api/v1/sources/')
        ? JSON.stringify({ ...JSON.parse(dryReport).items[0], to: 'Resolved', elementId: 'id-b', candidates: [] })
        : dryReport;
      return new Response(body, { status: 200, headers: { 'Content-Type': 'application/json' } });
    }),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

function mount(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <TestProviders>
      <QueryClientProvider client={client}>
        <ElementIdsModal dataSourceId={3} onClose={() => undefined} />
      </QueryClientProvider>
    </TestProviders>,
  );
}

describe('all1217-pi-data-flow: ID елементів AF', () => {
  it(
    'неоднозначне імʼя — перелік кандидатів з повними шляхами, обраний ID іде в PUT',
    async () => {
      stub();
      mount();

      await waitFor(() => expect(document.querySelector('[data-element-id-row="1300-EDV-001|Flow"]')).not.toBeNull());
      expect(calls[0]).toMatchObject({ method: 'POST', url: '/api/v1/data-sources/3/entities/element-ids?apply=false' });
      expect(document.querySelector('[data-element-id-row="1300-EDV-001|Flow"]')?.getAttribute('data-element-id-state')).toBe('Ambiguous');
      expect(document.querySelector('[data-element-id-choose="1300-EDV-001|Flow"]')).not.toBeNull();
      expect(document.querySelector('[data-element-id-choose="0001|Name_En"]')).toBeNull();

      fireEvent.click(screen.getByRole('textbox', { name: /piflow\.elementIdChoose/ }));
      fireEvent.click(await screen.findByText(/South\\1300-EDV-001 · id-b/));
      fireEvent.click(screen.getByRole('button', { name: /piflow\.elementIdSave/ }));

      await waitFor(() => expect(calls.some((c) => c.method === 'PUT')).toBe(true));
      const put = calls.find((c) => c.method === 'PUT');
      expect(put?.url).toBe('/api/v1/sources/11/element-id');
      expect(JSON.parse(put?.body ?? '{}')).toEqual({ elementId: 'id-b' });
    },
    60_000,
  );

  it(
    '«Зберегти ID» — запис apply=true',
    async () => {
      stub();
      mount();

      await waitFor(() => expect(document.querySelector('[data-element-ids-table]')).not.toBeNull());
      fireEvent.click(screen.getByRole('button', { name: /piflow\.elementIdsApply/ }));

      await waitFor(() =>
        expect(calls.map((c) => `${c.method} ${c.url}`)).toContain('POST /api/v1/data-sources/3/entities/element-ids?apply=true'),
      );
    },
    30_000,
  );
});
