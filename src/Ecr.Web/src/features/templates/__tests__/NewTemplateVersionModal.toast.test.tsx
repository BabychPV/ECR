import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { NewTemplateVersionModal } from '@/features/templates/NewTemplateVersionModal';
import { testTheme } from '@/test/render';

const notify = vi.hoisted(() => ({ showDone: vi.fn(), showApiError: vi.fn() }));
vi.mock('@/shared/ui/notify', () => notify);

/**
 * fx-admin-polish AC-1 (LOW): тост «створено з останньої версії» — лише коли є з чого клонувати (`cloneFrom !== null`);
 * перша версія шаблону — просто «Версію створено». Мутація: завжди `templates.versionCreated` — другий тест червоний.
 */
function show(cloneFrom: number | null): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async () => new Response(JSON.stringify({ id: 5 }), { status: 200, headers: { 'Content-Type': 'application/json' } })),
  );
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
        <NewTemplateVersionModal templateId={1} cloneFrom={cloneFrom} onClose={() => undefined} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
  vi.clearAllMocks();
});

async function createWith(number: string): Promise<void> {
  fireEvent.change(await screen.findByLabelText('⟦templates.versionNumber⟧'), { target: { value: number } });
  fireEvent.click(screen.getByRole('button', { name: '⟦common.save⟧' }));
}

describe('NewTemplateVersionModal: тост створення', () => {
  it('є попередня версія — «створено з останньої»', async () => {
    show(7);
    await createWith('2.0');
    await waitFor(() => {
      expect(notify.showDone).toHaveBeenCalledWith('⟦templates.versionCreated⟧');
    });
  });

  it('першої версії — без «з останньої»', async () => {
    show(null);
    await createWith('1.0');
    await waitFor(() => {
      expect(notify.showDone).toHaveBeenCalledWith('⟦templates.versionCreatedEmpty⟧');
    });
  });
});
