import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { cleanup, configure, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { loadCatalog } from '@/shared/i18n';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { testTheme } from '@/test/render';
import type { GasStreamDetail, GasVersion } from '../api';
import StreamDetailBody from '../StreamDetailBody';

/**
 * Stream drawer (D-610): version scale "from month — to month", version deletion with confirmation (the dialog says the previous
 * version will be extended), a closed version — view only.
 *
 * ⛔ Proof: remove ``setDeleting`` from the row's "Delete" button — "version deletion…" is red (no dialog).
 */
configure({ asyncUtilTimeout: 10_000 });

const version = (id: number, from: string, to: string | null, locks: GasVersion['locks'] = []): GasVersion => ({
  id,
  validFrom: from,
  validTo: to,
  temperatureC: '20',
  densityOp: null,
  mwHysys: null,
  z: null,
  ruleParse: null,
  legacyTypeId: null,
  legacyCompositionId: null,
  flertAliases: null,
  sum: '100',
  noComposition: false,
  components: [{ code: 'Methane', molPct: '100' }],
  locks,
});

const stream = (versions: GasVersion[]): GasStreamDetail => ({
  id: 11,
  streamId: 9130,
  number: '416',
  name: 'Flare 416',
  isOnshore: true,
  isSour: false,
  isHmb: false,
  hmbDoc: null,
  group: 1,
  hidden: false,
  canEdit: true,
  cases: [{ name: 'SOR', versions }],
});

beforeAll(async () => {
  vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ languageCode: 'en', revision: 1, strings: Catalog }))));
  await loadCatalog('en', 'private');
  vi.unstubAllGlobals();
});

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

function show(detail: GasStreamDetail, onChanged = vi.fn()): ReturnType<typeof vi.fn> {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={new QueryClient()}>
        <StreamDetailBody stream={detail} components={[]} sumCheck={{ registryCode: 'CASES', ruleCode: 'PARTS_SUM', tolerance: '0.5', lowSumBelow: '90' }} onChanged={onChanged} />
      </QueryClientProvider>
    </MantineProvider>,
  );
  return onChanged;
}

describe('D-610: шторка потоку', () => {
  it('видалення версії: діалог каже, що попередня продовжиться, і шле DELETE', async () => {
    const calls: string[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (url: RequestInfo | URL, init?: RequestInit) => {
        calls.push(`${init?.method ?? 'GET'} ${String(url)}`);
        return new Response(JSON.stringify({ stream: null, queuedYears: [], failedYears: [] }), {
          headers: { 'Content-Type': 'application/json' },
        });
      }),
    );
    const onChanged = show(stream([version(1, '2022-01-01', '2026-03-01'), version(2, '2026-03-01', null)]));

    const row = screen.getAllByTestId('gas-version-row').find((r) => r.getAttribute('data-from') === '2026-03-01')!;
    fireEvent.click(within(row).getByRole('button', { name: Catalog['gasComposition.deleteVersion']! }));

    const dialog = await screen.findByRole('dialog');
    expect(dialog.textContent).toContain('January 2022');
    fireEvent.click(within(dialog).getByRole('button', { name: Catalog['common.delete']! }));

    await waitFor(() => expect(onChanged).toHaveBeenCalled());
    expect(calls).toContain('DELETE /api/v1/gas-composition/versions/2');
  });

  // F418. ⛔ Proof: without the version in the call the address has no `baseVersion`; without the refusal branch the dialog stays with the old values.
  it('deleting sends the version that is shown; after a refusal the dialog closes and the stream is read again', async () => {
    const calls: string[] = [];
    vi.stubGlobal(
      'fetch',
      vi.fn(async (url: RequestInfo | URL, init?: RequestInit) => {
        calls.push(`${init?.method ?? 'GET'} ${String(url)}`);
        return init?.method === 'DELETE'
          ? new Response(JSON.stringify({ title: 'Changed', status: 409, errorCode: 'ECR-REG-4093', messageKey: 'err.ECR-REG-4093.gasVersionChanged', correlationId: 'c' }), {
              status: 409,
              headers: { 'Content-Type': 'application/json' },
            })
          : new Response(JSON.stringify(stream([])), { headers: { 'Content-Type': 'application/json' } });
      }),
    );
    const onChanged = show(stream([{ ...version(2, '2026-03-01', null), version: '3.0A' }]));
    fireEvent.click(screen.getByRole('button', { name: Catalog['gasComposition.deleteVersion']! }));
    fireEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: Catalog['common.delete']! }));

    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    await waitFor(() => expect(calls.some((c) => c.startsWith('GET ') && c.endsWith('/gas-composition/streams/11'))).toBe(true));
    expect(calls).toContain('DELETE /api/v1/gas-composition/versions/2?baseVersion=3.0A');
    expect(onChanged).not.toHaveBeenCalled();
  });

  // F418. ⛔ Proof: without `rereadIfGone` in the two `onError` the question stays open, and the new name can be saved again and again.
  it.each(['deleteVersion', 'renameCase'])('%s of what someone else deleted: the question closes, a typed name stays and cannot be saved', async (action) => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () =>
        new Response(JSON.stringify({ title: 'Gone', status: 404, errorCode: 'ECR-REG-0404', messageKey: 'err.ECR-REG-0404.gasCompositionVersion', correlationId: 'c' }), {
          status: 404,
          headers: { 'Content-Type': 'application/json' },
        }),
      ),
    );
    const onChanged = show(stream([version(2, '2026-03-01', null)]));
    fireEvent.click(screen.getByRole('button', { name: Catalog[`gasComposition.${action}`]! }));
    const dialog = await screen.findByRole('dialog');
    if (action === 'renameCase') fireEvent.change(within(dialog).getByRole('textbox'), { target: { value: 'Other' } });
    const act = within(dialog).getByRole<HTMLButtonElement>('button', { name: Catalog[action === 'renameCase' ? 'gasComposition.editor.save' : 'common.delete']! });
    fireEvent.click(act);

    if (action === 'renameCase') {
      expect((await within(dialog).findByTestId('gas-gone-meanwhile')).textContent).toBe(Catalog['gasComposition.goneMeanwhile']);
      expect(within(dialog).getByRole<HTMLInputElement>('textbox').value).toBe('Other');
      expect(act.disabled).toBe(true);
    } else {
      await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
    }
    expect(onChanged).not.toHaveBeenCalled();
  });

  // F418. ⛔ Proof, a row each: keep "gone" for the drawer and not for the case; put the case read again into whatever dialog is open (the next save
  // would rename the first case); close whatever dialog is open.
  it.each([
    [404, { title: 'Gone', status: 404, errorCode: 'ECR-REG-0404', messageKey: 'err.ECR-REG-0404.gasCompositionCase', correlationId: 'c' }],
    [409, { title: 'Changed', status: 409, errorCode: 'ECR-REG-4093', messageKey: 'err.ECR-REG-4093.gasCaseChanged', correlationId: 'c' }],
    [200, { stream: null, queuedYears: [], failedYears: [] }],
  ])('the late answer %i to a rename that was cancelled does nothing to the dialog of the next case', async (status, body) => {
    let answer = (_: Response): void => undefined;
    const one = stream([version(1, '2026-03-01', null)]);
    const both = { ...one, cases: [{ ...one.cases[0]!, name: 'First' }, { ...one.cases[0]!, name: 'Second' }] };
    vi.stubGlobal('fetch', vi.fn(async (_url: RequestInfo | URL, init?: RequestInit) =>
      init?.method === 'PUT'
        ? new Promise<Response>((resolve) => { answer = resolve; })
        : new Response(JSON.stringify(both), { headers: { 'Content-Type': 'application/json' } })));
    show(both);
    const rename = async (index: number): Promise<HTMLElement> => {
      fireEvent.click(screen.getAllByRole('button', { name: Catalog['gasComposition.renameCase']!, hidden: true })[index]!);
      const dialog = await screen.findByRole('dialog');
      fireEvent.change(within(dialog).getByRole('textbox'), { target: { value: 'Other' } });
      return dialog;
    };
    const save = (dialog: HTMLElement): HTMLButtonElement => within(dialog).getByRole('button', { name: Catalog['gasComposition.editor.save']! });

    const first = await rename(0);
    fireEvent.click(save(first));
    await waitFor(() => expect(vi.mocked(fetch)).toHaveBeenCalled());
    fireEvent.click(within(first).getByRole('button', { name: Catalog['common.cancel']! }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());

    const second = await rename(1);
    expect(save(second).disabled).toBe(true);
    answer(new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } }));

    await waitFor(() => expect(save(second).disabled).toBe(false));
    expect(screen.getByRole('dialog').textContent).toContain(Catalog['gasComposition.renameCaseTitle']!.replace('{case}', 'Second'));
    expect(within(second).queryByTestId('gas-gone-meanwhile')).toBeNull();
    expect(within(second).getByRole<HTMLInputElement>('textbox').value).toBe('Other');
  });

  it('a version off 100 % carries its mark after saving, also in a closed month, where nothing can be changed', () => {
    const off = { ...version(1, '2022-01-01', '2026-03-01', [{ period: '2025-03', reason: 'approved' }]), sum: '95' };
    show(stream([off, version(2, '2026-03-01', null)]));

    const rows = screen.getAllByTestId('gas-version-row');
    const closed = rows.find((r) => r.getAttribute('data-from') === '2022-01-01')!;
    const good = rows.find((r) => r.getAttribute('data-from') === '2026-03-01')!;
    expect(within(closed).getByTestId('gas-version-off').textContent).toBe(Catalog['gasComposition.statDeviating']);
    expect(within(closed).queryByRole('button', { name: Catalog['gasComposition.edit']! })).toBeNull();
    expect(within(good).queryByTestId('gas-version-off')).toBeNull();
  });

  it('замкнена версія: позначка з періодами, «Open» замість «Edit», без «Delete»', () => {
    show(stream([version(1, '2022-01-01', null, [{ period: '2025-03', reason: 'approved' }])]));

    const row = screen.getByTestId('gas-version-row');
    expect(within(row).getByTestId('gas-version-lock').textContent).toContain('2025-03');
    expect(within(row).getByRole('button', { name: Catalog['gasComposition.view']! })).toBeTruthy();
    expect(within(row).queryByRole('button', { name: Catalog['gasComposition.deleteVersion']! })).toBeNull();
  });
});
