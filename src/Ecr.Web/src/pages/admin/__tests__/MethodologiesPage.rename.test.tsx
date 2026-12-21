import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MethodologiesPage } from '@/pages/admin/MethodologiesPage';
import { testTheme } from '@/test/render';

/**
 * ms-rename AC-3: the «Rename» action in the methodology row menu → dialog (label and field on one line, focus in the field,
 * Enter = Save, Esc = Cancel) → `PUT /api/v1/methodologies/{id}/name`; without `Calculation.EditFormula` there is no action.
 *
 * ⛔ Mutations: remove `data-autofocus` in `RenameMethodologyDialog` — the first test (focus) is red; the permission condition in the menu — the third is red; `name.trim()` → `name` — the fourth is red.
 */
const methodologies = [
  {
    id: 1,
    code: 'ECW_C05_01',
    nameL10n: { values: { en: 'ECW_C05_01' } },
    versions: [
      {
        id: 10,
        versionNumber: 1,
        engine: 'Script',
        level: 'Configuration',
        status: 'Published',
        effectiveFrom: null,
        numericMode: 'Legacy',
        calendarMode: 'Actual',
        traceLevel: 'ErrorsOnly',
      },
    ],
  },
];

const json = (body: unknown): Response =>
  new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } });

interface Sent {
  readonly method: string;
  readonly url: string;
  readonly body: unknown;
}

function show(permissions: readonly string[]): Sent[] {
  const sent: Sent[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? 'GET';
      if (method !== 'GET') {
        sent.push({ method, url, body: typeof init?.body === 'string' ? JSON.parse(init.body) : null });
        return json({ methodologyId: 1, code: 'ECW_C05_01', nameL10n: { values: { en: 'Flare gas' } } });
      }
      if (url.endsWith('/api/v1/me')) {
        return json({
          denies: [],
          grants: {},
          isSimulation: false,
          language: 'en',
          mustChangePassword: false,
          permissions,
          simulatedForUserId: null,
          userId: 1,
          userName: 'tester',
        });
      }
      if (url.includes('/api/v1/methodologies')) return json(methodologies);

      return json(null);
    }),
  );
  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <MethodologiesPage />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );

  return sent;
}

async function openRename(): Promise<HTMLElement> {
  const row = (await screen.findByText('ECW_C05_01')).closest('tr') as HTMLElement;
  fireEvent.click(within(row).getByRole('button', { name: '⟦methodologies.moreActions⟧' }));
  fireEvent.click(await screen.findByRole('menuitem', { name: '⟦methodologies.rename⟧' }));

  return screen.findByRole('dialog');
}

afterEach(() => vi.unstubAllGlobals());

describe('MethodologiesPage: ms-rename', () => {
  it('Rename: підпис і поле на одній лінії, фокус у полі, Enter зберігає й закриває', async () => {
    const sent = show(['Calculation.View', 'Calculation.EditFormula']);
    const dialog = await openRename();

    const input = within(dialog).getByLabelText('⟦methodologies.name⟧') as HTMLInputElement;
    // Name = code: the field is empty, the code is in the placeholder hint.
    expect(input.value).toBe('');
    expect(input.placeholder).toBe('ECW_C05_01');
    // Label and field — on one line (one group, no wrapping).
    const label = within(dialog).getByText('⟦methodologies.name⟧');
    const line = label.parentElement as HTMLElement;
    expect(line.contains(input)).toBe(true);
    expect(line.getAttribute('style') ?? '').toContain('--group-wrap: nowrap');
    await waitFor(() => {
      expect(document.activeElement).toBe(input);
    });

    fireEvent.change(input, { target: { value: 'Flare gas' } });
    fireEvent.keyDown(input, { key: 'Enter' });

    await waitFor(() => {
      expect(sent).toEqual([{ method: 'PUT', url: '/api/v1/methodologies/1/name', body: { name: 'Flare gas' } }]);
    });
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).toBeNull();
    });
  });

  it('Esc закриває діалог без запису', async () => {
    const sent = show(['Calculation.View', 'Calculation.EditFormula']);
    const dialog = await openRename();
    const input = within(dialog).getByLabelText('⟦methodologies.name⟧');

    fireEvent.change(input, { target: { value: 'Never saved' } });
    fireEvent.keyDown(input, { key: 'Escape' });

    await waitFor(() => {
      expect(screen.queryByRole('dialog')).toBeNull();
    });
    expect(sent).toEqual([]);
  });

  it('без права Calculation.EditFormula дії «Rename» у меню немає', async () => {
    show(['Calculation.View']);
    const row = (await screen.findByText('ECW_C05_01')).closest('tr') as HTMLElement;
    fireEvent.click(within(row).getByRole('button', { name: '⟦methodologies.moreActions⟧' }));

    expect(await screen.findByRole('menuitem', { name: '⟦methodologies.versionsTitle⟧' })).toBeTruthy();
    expect(screen.queryByRole('menuitem', { name: '⟦methodologies.rename⟧' })).toBeNull();
  });

  it('пробіли по краях обрізаються; кнопка Save шле той самий PUT', async () => {
    const sent = show(['Calculation.View', 'Calculation.EditFormula']);
    const dialog = await openRename();

    fireEvent.change(within(dialog).getByLabelText('⟦methodologies.name⟧'), { target: { value: '  Flare gas  ' } });
    fireEvent.click(within(dialog).getByTestId('methodology-rename-save'));

    await waitFor(() => {
      expect(sent).toEqual([{ method: 'PUT', url: '/api/v1/methodologies/1/name', body: { name: 'Flare gas' } }]);
    });
  });
});
