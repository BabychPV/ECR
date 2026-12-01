import { describe, it, expect, vi, afterEach } from 'vitest';
import { configure, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { MantineProvider } from '@mantine/core';
import { MemoryRouter } from 'react-router-dom';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { RegistryDeletionPanel } from '@/features/registries/deletion/RegistryDeletionPanel';
import { testTheme } from '@/test/render';

/**
 * ✎ 29.11 (P-1129-REGDEL): «Архів і видалення» довідника — архів з причиною; остаточне видалення лише архівованого,
 * з ТОЧНИМ кодом і причиною; блокери видно, кнопка недоступна.
 *
 * Мутації (вручну, RED → GREEN): (1) у `RegistryDeletionModal` прибрати `typed === code` — червоніє «код у іншому
 * регістрі»; (2) прибрати `reason.trim().length > 0` — червоніє «без причини»; (3) прибрати `blocker !== null` з
 * `blocked` — червоніє «блокери».
 */

configure({ asyncUtilTimeout: 20_000 });

const Slow = 120_000;

interface Preview {
  readonly isArchived: boolean;
  readonly archiveBlocker: string | null;
  readonly restoreBlocker: string | null;
  readonly purgeBlocker: string | null;
  readonly blockers?: { kind: string; location: string; count: number }[];
}

function respond(preview: Preview): { posts: { url: string; body: string }[] } {
  const state = { posts: [] as { url: string; body: string }[] };

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (init?.method === 'POST') {
        state.posts.push({ url, body: String(init.body) });
        return new Response(null, { status: 204 });
      }
      if (url.includes('/deletion-preview')) {
        return new Response(
          JSON.stringify({
            registryDefId: 54,
            code: 'cl1',
            nameL10n: { en: 'cl1' },
            isArchived: preview.isArchived,
            counts: {
              entries: 5, values: 0, entryKeys: 0, entryLinks: 0, fields: 1, keyDefs: 0, rules: 0, levels: 0,
              importProfiles: 0, registryUses: 0, grants: 0, drafts: 1, historyRows: 7,
            },
            blockers: preview.blockers ?? [],
            archiveBlocker: preview.archiveBlocker,
            restoreBlocker: preview.restoreBlocker,
            purgeBlocker: preview.purgeBlocker,
          }),
          { status: 200, headers: { 'Content-Type': 'application/json' } },
        );
      }

      return new Response('null', { status: 200, headers: { 'Content-Type': 'application/json' } });
    }),
  );

  return state;
}

function show(): void {
  render(
    <MantineProvider theme={testTheme}>
      <MemoryRouter initialEntries={['/admin/registries/cl1/definition']}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <RegistryDeletionPanel code="cl1" />
        </QueryClientProvider>
      </MemoryRouter>
    </MantineProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('RegistryDeletionPanel (✎ 29.11, P-1129-REGDEL)', () => {
  it(
    'не архівований: лише «Archive registry…»; архів — з причиною, POST з тілом',
    async () => {
      const state = respond({ isArchived: false, archiveBlocker: null, restoreBlocker: 'x', purgeBlocker: 'x' });
      show();

      await userEvent.click(await screen.findByRole('button', { name: '⟦registries.deletion.archive⟧' }));
      expect(screen.queryByRole('button', { name: '⟦registries.deletion.purge⟧' })).toBeNull();
      const dialog = await screen.findByRole('dialog');
      await waitFor(() => expect(dialog.querySelector('[data-registry-delete-counts]')?.textContent).toContain('entries=5'));

      const confirm = within(dialog).getByRole('button', { name: '⟦registries.deletion.confirmArchive⟧' });
      expect(confirm.hasAttribute('disabled')).toBe(true);
      await userEvent.type(within(dialog).getByRole('textbox', { name: /registries\.deletion\.reason/ }), 'test registry');
      await waitFor(() => expect(confirm.hasAttribute('disabled')).toBe(false));
      await userEvent.click(confirm);

      await waitFor(() => expect(state.posts.map((p) => p.url)).toEqual(['/api/v1/registries/cl1/archive']));
      expect(JSON.parse(state.posts[0]!.body)).toEqual({ reason: 'test registry' });
    },
    Slow,
  );

  it(
    'архівований: остаточне видалення лише з точним кодом (регістр) і причиною',
    async () => {
      const state = respond({ isArchived: true, archiveBlocker: 'x', restoreBlocker: null, purgeBlocker: null });
      show();

      expect(await screen.findByRole('button', { name: '⟦registries.deletion.restore⟧' })).toBeTruthy();
      await userEvent.click(screen.getByRole('button', { name: '⟦registries.deletion.purge⟧' }));
      const dialog = await screen.findByRole('dialog');
      expect(dialog.querySelector('[data-registry-delete-irreversible]')).not.toBeNull();

      const confirm = within(dialog).getByRole('button', { name: '⟦registries.deletion.confirmPurge⟧' });
      const code = within(dialog).getByRole('textbox', { name: /registries\.deletion\.typeCode/ });
      const reason = within(dialog).getByRole('textbox', { name: /registries\.deletion\.reason/ });

      // Код у іншому регістрі — недоступна.
      await userEvent.type(code, 'CL1');
      await userEvent.type(reason, 'test');
      expect(confirm.hasAttribute('disabled')).toBe(true);

      // Точний код без причини — недоступна.
      await userEvent.clear(code);
      await userEvent.type(code, 'cl1');
      await userEvent.clear(reason);
      expect(confirm.hasAttribute('disabled')).toBe(true);

      await userEvent.type(reason, 'test');
      await waitFor(() => expect(confirm.hasAttribute('disabled')).toBe(false));
      await userEvent.click(confirm);

      await waitFor(() => expect(state.posts.map((p) => p.url)).toEqual(['/api/v1/registries/cl1/purge']));
      expect(JSON.parse(state.posts[0]!.body)).toEqual({ code: 'cl1', reason: 'test' });
    },
    Slow,
  );

  it(
    'блокери: вид і місце видно, причина й код недоступні, POST немає',
    async () => {
      const state = respond({
        isArchived: true,
        archiveBlocker: 'x',
        restoreBlocker: null,
        purgeBlocker: 'err.ECR-REG-0409.registryInUse',
        blockers: [{ kind: 'templateColumn', location: 'cfg.ColumnDef.LookupRegistryDefId', count: 2 }],
      });
      show();

      await userEvent.click(await screen.findByRole('button', { name: '⟦registries.deletion.purge⟧' }));
      const dialog = await screen.findByRole('dialog');
      const blocker = await waitFor(() => {
        const node = dialog.querySelector('[data-registry-delete-blocker="references"]');
        expect(node).not.toBeNull();
        return node!;
      });
      expect(blocker.textContent).toContain('location=cfg.ColumnDef.LookupRegistryDefId');
      expect(blocker.textContent).toContain('registries.deletion.kind.templateColumn');
      expect(within(dialog).getByRole('textbox', { name: /registries\.deletion\.typeCode/ }).hasAttribute('disabled')).toBe(true);
      expect(within(dialog).getByRole('button', { name: '⟦registries.deletion.confirmPurge⟧' }).hasAttribute('disabled')).toBe(true);
      expect(state.posts).toEqual([]);
    },
    Slow,
  );
});
