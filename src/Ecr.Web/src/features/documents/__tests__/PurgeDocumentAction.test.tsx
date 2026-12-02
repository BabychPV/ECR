import { describe, it, expect, vi, afterEach } from 'vitest';
import { configure, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider, Menu } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import type { JSX } from 'react';
import { usePurgeDocumentAction } from '@/features/documents/PurgeDocumentAction';
import { testTheme } from '@/test/render';

/**
 * ✎ 29.11 (document-purge): «Delete document with data…» у меню «More» — лише з правом `Project.DeleteWithData`; діалог
 * показує кількості й місяці; кнопка — лише після ТОЧНОГО ключа документа й причини; залежні (B80) — причина видима,
 * видалення недоступне.
 *
 * Мутації (вручну, RED → GREEN): (1) у `usePurgeDocumentAction` прибрати `allowed &&` — червоніє перший тест; (2) у
 * `PurgeDocumentModal` прибрати `typed === code` — червоніє другий; (3) прибрати `data.blocker !== null` — червоніє
 * третій.
 */

configure({ asyncUtilTimeout: 20_000 });

const Slow = 120_000;

interface Preview {
  readonly blocker: string | null;
  readonly dependants: { documentId: number; businessKey: string; projectCode: string; reason: string }[];
}

function respond(preview: Preview = { blocker: null, dependants: [] }): { posts: { url: string; body: string }[] } {
  const state = { posts: [] as { url: string; body: string }[] };

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const json = (body: unknown, code = 200): Response =>
        new Response(JSON.stringify(body), { status: code, headers: { 'Content-Type': 'application/json' } });

      if (init?.method === 'POST') {
        state.posts.push({ url, body: String(init.body) });
        return new Response(null, { status: 204 });
      }
      if (url.includes('/deletion-preview')) {
        return json({
          documentId: 100,
          projectId: 7,
          projectCode: 'LANDUI2026',
          code: 'TEST-B12',
          templateCode: 'HSE400',
          counts: {
            cells: 42, calculationResults: 7, calculationRuns: 2, calculationIssues: 1,
            approvalEvents: 5, approvalStates: 4, submissionSnapshots: 3, chatMessages: 6,
          },
          dataMonths: [202601, 202602],
          archivedPeriodKeys: [],
          dependants: preview.dependants,
          eventMaps: [],
          approvedMonths: [202602],
          blocker: preview.blocker,
        });
      }

      return json(null);
    }),
  );

  return state;
}

function Harness({ allowed }: { readonly allowed: boolean }): JSX.Element {
  const action = usePurgeDocumentAction({ documentId: 100, businessKey: 'TEST-B12', allowed });
  return (
    <>
      <Menu opened>
        <Menu.Target>
          <button type="button">More</button>
        </Menu.Target>
        <Menu.Dropdown>
          <Menu.Item>Other</Menu.Item>
          {action.menuItem}
        </Menu.Dropdown>
      </Menu>
      {action.dialog}
    </>
  );
}

function show(allowed: boolean): void {
  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={['/documents/100']}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <Harness allowed={allowed} />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

async function openDialog(): Promise<HTMLElement> {
  await userEvent.click(await screen.findByRole('menuitem', { name: '⟦documents.purge.menu⟧' }));
  return screen.findByRole('dialog');
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('PurgeDocumentAction: Delete document with data (✎ 29.11)', () => {
  it(
    'без права Project.DeleteWithData пункту немає',
    async () => {
      respond();
      show(false);

      await screen.findByRole('menuitem', { name: 'Other' });
      expect(screen.queryByRole('menuitem', { name: '⟦documents.purge.menu⟧' })).toBeNull();
      expect(document.querySelector('[data-purge-document]')).toBeNull();
    },
    Slow,
  );

  it(
    'діалог показує кількості й місяці; кнопка — лише після точного ключа й причини; POST із тілом',
    async () => {
      const state = respond();
      show(true);
      const dialog = await openDialog();

      await waitFor(() => expect(dialog.querySelector('[data-purge-counts]')?.textContent).toContain('cells=42'));
      expect(dialog.querySelector('[data-purge-counts]')?.textContent).toContain('messages=6');
      expect(dialog.querySelector('[data-purge-irreversible]')?.textContent).toContain('project=LANDUI2026');
      expect(dialog.querySelector('[data-purge-approved-months]')).not.toBeNull();

      const confirm = within(dialog).getByRole('button', { name: '⟦projects.purge.confirm⟧' });
      const code = within(dialog).getByRole('textbox', { name: /documents\.purge\.typeCode/ });
      const reason = within(dialog).getByRole('textbox', { name: /projects\.purge\.reason/ });

      const label = dialog.querySelector(`label[for="${code.id}"]`);
      expect(label?.querySelector('[data-purge-code]')?.textContent).toBe('TEST-B12');

      // Ключ набрано не точно (регістр) — недоступна.
      await userEvent.type(code, 'test-b12');
      await userEvent.type(reason, 'тестовий документ');
      expect(confirm.hasAttribute('disabled')).toBe(true);

      // Точний ключ, але без причини — недоступна.
      await userEvent.clear(code);
      await userEvent.type(code, 'TEST-B12');
      await userEvent.clear(reason);
      expect(confirm.hasAttribute('disabled')).toBe(true);

      await userEvent.type(reason, 'тестовий документ');
      await waitFor(() => expect(confirm.hasAttribute('disabled')).toBe(false));
      await userEvent.click(confirm);

      await waitFor(() => expect(state.posts.map((p) => p.url)).toEqual(['/api/v1/documents/100/purge']));
      expect(JSON.parse(state.posts[0]!.body)).toEqual({ code: 'TEST-B12', reason: 'тестовий документ' });
    },
    Slow,
  );

  it(
    'документи, що читають цей (B80): перелік видно, видалення недоступне',
    async () => {
      const state = respond({
        blocker: 'err.ECR-DOC-0409.purgeHasDependants',
        dependants: [{ documentId: 501, businessKey: 'LAND-2026', projectCode: 'LANDUI2026', reason: 'Source:HSE400:2026' }],
      });
      show(true);
      const dialog = await openDialog();

      const blocker = await waitFor(() => {
        const node = dialog.querySelector('[data-purge-blocker="dependants"]');
        expect(node).not.toBeNull();
        return node!;
      });
      expect(blocker.textContent).toContain('project=LANDUI2026, key=LAND-2026');
      expect(within(dialog).getByRole('textbox', { name: /documents\.purge\.typeCode/ }).hasAttribute('disabled')).toBe(true);
      expect(within(dialog).getByRole('button', { name: '⟦projects.purge.confirm⟧' }).hasAttribute('disabled')).toBe(true);
      expect(state.posts).toEqual([]);
    },
    Slow,
  );

  it(
    '✎ b27 AC-2: частина залежних невидима — перегляд каже лише «приховані», без назв і кількості; видалення недоступне',
    async () => {
      const state = respond({ blocker: 'err.ECR-DOC-0409.purgeHasDependantsHidden', dependants: [] });
      show(true);
      const dialog = await openDialog();

      const hidden = await waitFor(() => {
        const node = dialog.querySelector('[data-purge-blocker="dependantsHidden"]');
        expect(node).not.toBeNull();
        return node!;
      });
      expect(hidden.textContent).toContain('⟦documents.purge.dependantsHidden⟧');
      expect(dialog.querySelector('[data-purge-blocker="dependants"]')).toBeNull();
      expect(within(dialog).getByRole('textbox', { name: /documents\.purge\.typeCode/ }).hasAttribute('disabled')).toBe(true);
      expect(state.posts).toEqual([]);
    },
    Slow,
  );
});
