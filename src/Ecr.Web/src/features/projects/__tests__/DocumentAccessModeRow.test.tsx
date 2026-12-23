import { afterEach, describe, expect, it, vi } from 'vitest';
import { configure, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { DocumentAccessModeRow } from '@/features/projects/DocumentAccessModeRow';
import { testTheme } from '@/test/render';

/**
 * P-1129-ACCESS: режим доступу проєкту. ⛔ Мутації: слати поточний режим замість протилежного — червоніє перший; не малювати
 * причин — червоніє другий; кнопка без `canChange` — червоніє третій.
 */
configure({ asyncUtilTimeout: 20_000 });
const Slow = 60_000;

function show(mode: 'Legacy' | 'OwnerScoped', canChange: boolean, status = 200, body: unknown = { projectId: 7, mode: 'OwnerScoped' }): string[] {
  const bodies: string[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (_input: RequestInfo | URL, init?: RequestInit) => {
      if (init?.method === 'PUT') bodies.push(String(init.body));
      return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': status === 200 ? 'application/json' : 'application/problem+json' } });
    }),
  );
  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter>
        <QueryClientProvider client={new QueryClient()}>
          <DocumentAccessModeRow projectId={7} mode={mode} canChange={canChange} />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );

  return bodies;
}

afterEach(() => vi.unstubAllGlobals());

describe('DocumentAccessModeRow', () => {
  it('вмикає режим власника після підтвердження', async () => {
    const bodies = show('Legacy', true);
    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: /accessMode\.turnOn/ }));
    const dialog = await screen.findByRole('dialog');
    const confirm = Array.from(dialog.querySelectorAll('button')).find((b) => /accessMode\.turnOn/.test(b.textContent ?? ''));
    await user.click(confirm as HTMLButtonElement);
    expect(bodies.map((b) => JSON.parse(b) as unknown)).toEqual([{ mode: 'OwnerScoped' }]);
  }, Slow);

  it('409 accessModeBusy — причини з посиланнями на документи', async () => {
    show('Legacy', true, 409, {
      title: 'Busy', status: 409, errorCode: 'ECR-PRJ-4091', correlationId: 'c', detail: 'busy',
      // Сервер кладе деталі полями тіла (RFC 9457), клієнт збирає їх у extensions2.
      ...{
        messageKey: 'err.ECR-PRJ-4091.accessModeBusy',
        items: [
          { kind: 'SubmittedSheet', documentId: 96, documentKey: 'LAND-96', sheetCode: 'S1', tableCode: null, periodKey: 202601, monthNumber: null },
          { kind: 'ForeignAssignment', documentId: 98, documentKey: 'HSE-98', sheetCode: null, tableCode: null, periodKey: null, monthNumber: 3 },
        ],
      },
    });
    const user = userEvent.setup();
    await user.click(screen.getByRole('button', { name: /accessMode\.turnOn/ }));
    const dialog = await screen.findByRole('dialog');
    const confirm = Array.from(dialog.querySelectorAll('button')).find((b) => /accessMode\.turnOn/.test(b.textContent ?? ''));
    await user.click(confirm as HTMLButtonElement);
    expect((await screen.findByRole('link', { name: 'LAND-96' })).getAttribute('href')).toBe('/documents/96?periodKey=202601&focusMonth=1');
    expect(screen.getByRole('link', { name: 'HSE-98' }).getAttribute('href')).toBe('/documents/98?panel=edit-assignments');
  }, Slow);

  it('без права — лише стан, без кнопки', () => {
    show('OwnerScoped', false);
    expect(screen.getByTestId('access-mode-current').textContent).toMatch(/accessMode\.owner/);
    expect(screen.queryByRole('button')).toBeNull();
  }, Slow);
});
