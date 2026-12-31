import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, configure, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { loadCatalog } from '@/shared/i18n';
import { Catalog } from '@/test/__tests__/a11yFixtures';
import { testTheme } from '@/test/render';
import { GasCompositionPage } from '../GasCompositionPage';

/**
 * F418: someone else deletes the stream while its form is open. The list no longer has it, but the drawer with the form stays until the person
 * closes the form. Mutation: take `typed` out of `openId` in `GasCompositionPage` - the drawer goes and what was typed with it.
 */
configure({ asyncUtilTimeout: 10_000 });

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

const Stream = {
  id: 11,
  streamId: 9130,
  number: '416',
  name: 'Units 331-332 flare',
  isOnshore: true,
  isSour: true,
  isHmb: true,
  hidden: false,
  caseCount: 0,
  versionCount: 0,
  latestFrom: null,
  deviatingVersions: 0,
  lowSumVersions: 0,
  noCompositionVersions: 0,
};

const Version = {
  id: 7, validFrom: '2026-01-01', validTo: null, temperatureC: null, densityOp: null, mwHysys: null, z: null, ruleParse: null, legacyTypeId: null,
  legacyCompositionId: null, flertAliases: null, sum: '100', noComposition: false, components: [], locks: [], version: 'v1',
};
const Detail = {
  ...Stream, hmbDoc: null, group: 1, canEdit: true, version: 'v1', contentVersion: 'c1', cases: [{ name: 'North', version: 'v1', versions: [Version] }],
};

afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
});

describe('Gas composition: the stream is deleted while a form of it is open', () => {
  it.each([
    ['gasComposition.editStream', 'gasComposition.stream.name', 'My name'],
    ['gasComposition.edit', 'gasComposition.editor.temperature', '21'],
    ['gasComposition.renameCase', 'gasComposition.caseName', 'My case'],
  ])('%s: what was typed stays after the list has lost the stream, and closing the form closes the drawer', async (open, field, value) => {
    let deleted = false;
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input);
        if (url.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Catalog });
        if (url.includes('/api/v1/me')) {
          return json({
            denies: [],
            grants: {},
            isSimulation: false,
            language: 'en',
            mustChangePassword: false,
            permissions: ['GasComposition.View', 'GasComposition.Edit'],
            simulatedForUserId: null,
            userId: 1,
            userName: 'tester',
          });
        }
        if (init?.method === 'PUT') deleted = true;
        if (deleted && /gas-composition\/(streams|versions)\/\d+(\/cases)?$/.test(url)) {
          return json({ title: 'Gone', status: 404, errorCode: 'ECR-REG-0404', messageKey: 'err.ECR-REG-0404.gasCompositionStream', correlationId: 'c' }, 404);
        }
        if (url.endsWith('/api/v1/gas-composition/streams')) {
          return json({ streams: deleted ? [] : [Stream], canEdit: true, canImport: false, import: { available: false, lastRun: null }, sumCheck: null });
        }
        if (url.endsWith('/api/v1/gas-composition/streams/11')) return json(Detail);
        if (url.endsWith('/api/v1/gas-composition/components')) return json([]);

        return json(null);
      }),
    );
    await loadCatalog('en', 'private');
    render(
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <MemoryRouter initialEntries={['/admin/gas-composition']}>
            <GasCompositionPage />
          </MemoryRouter>
        </QueryClientProvider>
      </MantineProvider>,
    );

    fireEvent.click(await screen.findByRole('button', { name: Stream.name }));
    fireEvent.click(await screen.findByRole('button', { name: Catalog[open]! }));
    const input = async (): Promise<HTMLInputElement> => screen.findByRole('textbox', { name: new RegExp(`^${Catalog[field]!}`) });
    fireEvent.change(await input(), { target: { value } });
    fireEvent.click(screen.getByRole('button', { name: Catalog['gasComposition.editor.save']! }));

    const notice = await screen.findByTestId('gas-gone-meanwhile');
    await waitFor(() => expect(screen.queryByRole('button', { name: Stream.name })).toBeNull());
    expect(notice.isConnected).toBe(true);
    expect((await input()).value).toBe(value);
    expect(screen.getByRole<HTMLButtonElement>('button', { name: Catalog['gasComposition.editor.save']! }).disabled).toBe(true);

    fireEvent.click(screen.getByRole('button', { name: Catalog['common.cancel']! }));
    await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull());
  });
});
