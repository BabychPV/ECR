import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { TestProviders } from '@/test/render';
import { ReclassifyEntitiesModal } from '@/features/integration/ReclassifyEntitiesModal';
import { SourceEntitiesQueryKey } from '@/features/integration/sourceEntityApi';

/**
 * PI-FLOW ui2 (AC-R): пробний прогін → таблиця → «Apply» → другий виклик з `apply=true` і скидання кешу сутностей.
 *
 * Мутаційні докази (2026-12-09, відкат): М3 — `apply=true` замінити на `apply=false` у `reclassifySourceEntities` →
 * червоніє «обидва виклики»; М4 — прибрати `invalidateQueries` з `onSuccess` → червоніє «скидає кеш».
 */
const report = (applied: boolean, toKind: string): string =>
  JSON.stringify({
    dataSourceId: 3,
    applied,
    items: [{ id: 1, code: 'Tpl', fromKind: 'Element', toKind, ownerEntityId: null, reason: toKind === 'Element' ? 'staysElement' : 'elementTemplate' }],
  });

let urls: string[] = [];

function stub(toKind: string): void {
  urls = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      urls.push(`${init?.method ?? 'GET'} ${String(input)}`);

      return new Response(report(String(input).endsWith('apply=true'), toKind), {
        status: 200,
        headers: { 'Content-Type': 'application/json' },
      });
    }),
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

function mount(): QueryClient {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <TestProviders>
      <QueryClientProvider client={client}>
        <ReclassifyEntitiesModal dataSourceId={3} onClose={() => undefined} />
      </QueryClientProvider>
    </TestProviders>,
  );

  return client;
}

describe('PI-FLOW ui2: класифікація наявних сутностей', () => {
  it('обидва виклики: пробний (apply=false), потім apply=true; кеш сутностей скидається', async () => {
    stub('ElementTemplate');
    const client = mount();
    const invalidate = vi.spyOn(client, 'invalidateQueries');

    await waitFor(() => expect(document.querySelector('[data-reclassify-row="Tpl"]')).not.toBeNull());
    expect(urls).toEqual(['POST /api/v1/data-sources/3/entities/reclassify?apply=false']);
    expect(document.body.textContent).toContain('piflow.reasonElementTemplate');

    fireEvent.click(screen.getByRole('button', { name: /piflow\.reclassifyApply/ }));

    await waitFor(() => expect(urls).toHaveLength(2));
    expect(urls[1]).toBe('POST /api/v1/data-sources/3/entities/reclassify?apply=true');
    await waitFor(() => expect(invalidate).toHaveBeenCalledWith({ queryKey: SourceEntitiesQueryKey }));
  });

  it('нічого не змінюється — «Apply» вимкнено', async () => {
    stub('Element');
    mount();

    await waitFor(() => expect(document.querySelector('[data-reclassify-row="Tpl"]')).not.toBeNull());
    expect((screen.getByRole('button', { name: /piflow\.reclassifyApply/ }) as HTMLButtonElement).disabled).toBe(true);
  });
});
