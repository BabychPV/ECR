import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { TestProviders } from '@/test/render';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { EmptySourcePick, SourceTablePicker } from '../SourceTablePicker';

vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string) => Catalog[key] ?? `⟦${key}⟧`,
}));

vi.mock('@/api/client', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/api/client')>()),
  apiFetch: vi.fn(() => Promise.resolve({ items: [] })),
}));

afterEach(cleanup);

describe('SourceTablePicker', () => {
  // Знайдено на стенді: вибір «факт за дозволом» мовчки лишав «Table rows» — обробник знав лише дві форми.
  it.each([
    ['Rows by month', 'MonthRows'],
    ['Fact by permit (a row per cell and permit)', 'PermitFact'],
  ])('форма рядків «%s» доходить до опису джерела', async (label, shape) => {
    const user = userEvent.setup();
    const onChange = vi.fn();
    render(
      <TestProviders>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <SourceTablePicker value={EmptySourcePick} onChange={onChange} />
        </QueryClientProvider>
      </TestProviders>,
    );

    await user.click(screen.getByRole('textbox', { name: 'Row shape' }));
    await user.click(await screen.findByRole('option', { name: label }));

    expect(onChange).toHaveBeenCalledWith({ ...EmptySourcePick, shape });
  });
});
