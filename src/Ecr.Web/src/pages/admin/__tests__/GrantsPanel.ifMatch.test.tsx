import { describe, it, expect, beforeEach, afterEach, vi } from 'vitest';
import { render, screen, fireEvent, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClientProvider, QueryClient } from '@tanstack/react-query';
import { theme } from '@/shared/theme/theme';
import { loadCatalog } from '@/shared/i18n';
import { GrantsPanel } from '@/pages/admin/GrantsPanel';
import type { ResourceGrantDto, RoleView } from '@/api/types';
import { withTestDefaults } from '@/test/render';
import { formatTime } from '@/shared/format';

/**
 * Role grants: the set version — `ETag` on `GET`, `If-Match` on `PUT`.
 *
 * ⛔ Until then two administrators of the same role silently overwrote each other's sets:
 * `PUT` replaces the set WHOLE, and nothing of the other's edit remained. The server
 * can check the version (`409 ECR-SEC-0409`), but the screen did not send it.
 *
 * ⚠ The server here is a real check model (version as a counter), not a fake
 * refusal: `409` arises only when `If-Match` has really gone stale, so
 * the test cannot turn green from a screen that does not send the header.
 *
 * ⚠ `fireEvent`, not `userEvent` (lazy panel, see `GrantsPanel.picker`).
 */

const Strings: Record<string, string> = {
  'security.role': 'Role',
  'grants.pickRole': 'Pick a role',
  'grants.pickRoleHint': 'Pick a role hint',
  'grants.add': 'Add grant',
  'grants.saved': 'Saved',
  'grants.kind': 'Resource kind',
  'grants.target': 'Resource',
  'grants.resourceName': 'Resolved name',
  'grants.resourceNameUnknown': 'Not found',
  'grants.level': 'Level',
  'grants.deny': 'Deny',
  'grants.remove': 'Remove',
  'grants.empty': 'Empty',
  'grants.emptyHint': 'Empty hint',
  'grants.pickerProject': 'Project',
  'grants.pickerNothingFound': 'Nothing found',
  'grants.pickerLoadFailed': 'Load failed',
  'grants.projectsCatalogHint': 'All projects hint',
  'grants.unsaved': 'Unsaved changes',
  'grants.pickResourceFirst': 'Pick a resource first',
  'grants.discardTitle': 'Discard changes of {role}?',
  'grants.discardText': 'Discard text',
  'grants.discardVerb': 'Discard changes',
  'grants.conflict': 'Someone else changed these grants',
  'err.ECR-SEC-0409': 'Security conflict',
  'common.save': 'Save',
  'common.cancel': 'Cancel',
  'common.loading': 'Loading',
  'common.notReadAgain': 'Not read again, as of {time}',
};

const Roles: RoleView[] = [
  { id: 10, code: 'Auditor', isActive: true, isBuiltIn: false, permissions: [], dangerousPermissions: [] },
];

const GrantableProjects = [
  { id: 41, code: 'PRJ-A', nameL10n: { values: { en: 'Alpha field' } } },
  { id: 42, code: 'PRJ-B', nameL10n: { values: { en: 'Bravo field' } } },
];

interface Put {
  readonly ifMatch: string | null;
  readonly grants: ResourceGrantDto[];
  readonly status: number;
}

let server: { grants: ResourceGrantDto[]; version: number };
let puts: Put[];
let grantGets: number;
let readsFail: boolean;

function tag(): string {
  return `"v${server.version}"`;
}

function json(data: unknown, init: ResponseInit = {}): Response {
  return new Response(JSON.stringify(data), {
    status: 200,
    ...init,
    headers: { 'Content-Type': 'application/json', ...(init.headers as Record<string, string> | undefined) },
  });
}

/** Server check model: `If-Match` must equal the current version. */
function put(init: RequestInit): Response {
  const ifMatch = new Headers(init.headers).get('If-Match');
  const body = JSON.parse(String(init.body)) as { grants: ResourceGrantDto[] };

  if (ifMatch !== tag()) {
    const status = ifMatch === null ? 422 : 409;
    puts.push({ ifMatch, grants: body.grants, status });

    return json(
      ifMatch === null
        ? { title: 'x', status, errorCode: 'ECR-REQ-0422', correlationId: 'c', messageKey: 'err.ECR-REQ-0422.roleGrantsIfMatch' }
        : { title: 'x', status, errorCode: 'ECR-SEC-0409', correlationId: 'c', messageKey: 'err.ECR-SEC-0409', version: `v${server.version}` },
      { status, headers: { 'Content-Type': 'application/problem+json' } },
    );
  }

  puts.push({ ifMatch, grants: body.grants, status: 204 });
  server = { grants: body.grants, version: server.version + 1 };

  return new Response(null, { status: 204, headers: { ETag: tag() } });
}

beforeEach(() => {
  server = { grants: [], version: 1 };
  puts = [];
  grantGets = 0;
  readsFail = false;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);

      if (url.includes('/ui-strings/')) return json({ languageCode: 'en', revision: 1, strings: Strings });
      if (url.includes('/roles/10/grants')) {
        if (init?.method === 'PUT') return put(init);
        grantGets += 1;
        if (readsFail) return json({ title: 'Down', status: 503, errorCode: 'ECR-SYS-0503', correlationId: `c${String(grantGets)}` }, { status: 503 });
        return json(server.grants, { headers: { ETag: tag() } });
      }
      if (url.includes('/api/v1/security/projects')) return json(GrantableProjects);

      return json([]);
    }),
  );
});

afterEach(() => {
  vi.unstubAllGlobals();
});

async function renderPanel(): Promise<QueryClient> {
  await loadCatalog('en', 'public');
  await loadCatalog('en', 'private');

  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <MantineProvider theme={withTestDefaults(theme)}>
      <QueryClientProvider client={client}>
        <GrantsPanel roles={Roles} />
      </QueryClientProvider>
    </MantineProvider>,
  );

  return client;
}

async function choose(field: string, option: string): Promise<void> {
  fireEvent.click(await screen.findByRole('textbox', { name: field }));
  fireEvent.click(await screen.findByRole('option', { name: option }));
}

async function addProject(index: number, option: string): Promise<void> {
  fireEvent.click(screen.getByRole('button', { name: 'Add grant' }));
  await choose(`Project ${index}`, option);
}

function save(): void {
  fireEvent.click(screen.getByRole('button', { name: 'Save' }));
}

/** Another administrator saved their set of the same role. */
function someoneElseSaves(grants: ResourceGrantDto[]): void {
  server = { grants, version: server.version + 1 };
}

describe('GrantsPanel: If-Match на заміні грантів ролі', () => {
  it('PUT несе ETag прочитаного набору, наступний — ETag відповіді PUT', async () => {
    await renderPanel();
    await choose('Role', 'Auditor');
    await screen.findByText('Empty');

    await addProject(1, 'Alpha field (PRJ-A)');
    save();
    await waitFor(() => expect(puts).toHaveLength(1));
    expect(puts[0]).toMatchObject({ ifMatch: '"v1"', status: 204 });

    await waitFor(() => expect(screen.queryByTestId('grants-unsaved')).toBeNull());
    await addProject(2, 'Bravo field (PRJ-B)');
    save();

    await waitFor(() => expect(puts).toHaveLength(2));
    expect(puts[1]).toMatchObject({ ifMatch: '"v2"', status: 204 });
  });

  it('409: гранти перечитано, конфлікт показано, чернетку збережено; повтор іде зі свіжою версією', async () => {
    await renderPanel();
    await choose('Role', 'Auditor');
    await screen.findByText('Empty');
    await addProject(1, 'Bravo field (PRJ-B)');

    someoneElseSaves([{ resourceKind: 'Project', resourceId: 41, level: 'Manage', isDeny: false, resourceName: 'PRJ-A' }]);
    const before = grantGets;
    save();

    expect(await screen.findByText('Someone else changed these grants')).not.toBeNull();
    expect(puts).toEqual([expect.objectContaining({ ifMatch: '"v1"', status: 409 })]);
    expect(grantGets).toBeGreaterThan(before);

    // The draft is the person's work: it was not replaced by the other administrator's set.
    expect(screen.getByText('PRJ-B')).not.toBeNull();
    expect(screen.queryByText('PRJ-A')).toBeNull();
    expect(screen.getByTestId('grants-unsaved')).not.toBeNull();

    // A conscious repeated save — already from the version that was re-read.
    save();
    await waitFor(() => expect(puts).toHaveLength(2));
    expect(puts[1]).toMatchObject({ ifMatch: '"v2"', status: 204 });
    await waitFor(() => expect(screen.queryByTestId('grants-conflict')).toBeNull());
  });

  it('фоновий перезапит не підміняє версію під зміненою чернеткою — збереження дає 409, а не мовчазне затирання', async () => {
    // ⛔ Mutation proof: take `If-Match` from the latest `GET` response
    // (`grants.data.etag`), not from the draft's baseline — here `204`.
    const client = await renderPanel();
    await choose('Role', 'Auditor');
    await screen.findByText('Empty');
    await addProject(1, 'Bravo field (PRJ-B)');

    someoneElseSaves([{ resourceKind: 'Project', resourceId: 41, level: 'Manage', isDeny: false, resourceName: 'PRJ-A' }]);
    const before = grantGets;
    await client.invalidateQueries({ queryKey: ['grants', 10] });
    await waitFor(() => expect(grantGets).toBeGreaterThan(before));

    save();

    await screen.findByText('Someone else changed these grants');
    expect(puts[0]).toMatchObject({ ifMatch: '"v1"', status: 409 });
    expect(server.grants).toEqual([expect.objectContaining({ resourceId: 41, level: 'Manage' })]);
  });

  it('F322: a failed re-read keeps the draft and says since when the set is; saving it over a newer set is refused, not written', async () => {
    const client = await renderPanel();
    await choose('Role', 'Auditor');
    await screen.findByText('Empty');
    await addProject(1, 'Bravo field (PRJ-B)');
    const readAt = client.getQueryState(['grants', 10])?.dataUpdatedAt ?? 0;

    const others: ResourceGrantDto[] = [{ resourceKind: 'Project', resourceId: 41, level: 'Manage', isDeny: false, resourceName: 'PRJ-A' }];
    someoneElseSaves(others);
    readsFail = true;
    await client.invalidateQueries({ queryKey: ['grants', 10] });

    await screen.findByText(`Not read again, as of ${formatTime(new Date(readAt))}`);
    expect(screen.getByText('PRJ-B')).not.toBeNull();
    expect(screen.getByTestId('grants-unsaved')).not.toBeNull();

    readsFail = false;
    save();
    await screen.findByText('Someone else changed these grants');
    expect(puts).toEqual([expect.objectContaining({ ifMatch: '"v1"', status: 409 })]);
    expect(server.grants).toEqual(others);
    expect(screen.getByText('PRJ-B')).not.toBeNull();
  });

  it('409 → «Discard changes» показує набір, який тепер на сервері', async () => {
    await renderPanel();
    await choose('Role', 'Auditor');
    await screen.findByText('Empty');
    await addProject(1, 'Bravo field (PRJ-B)');

    someoneElseSaves([{ resourceKind: 'Project', resourceId: 41, level: 'Manage', isDeny: false, resourceName: 'PRJ-A' }]);
    save();

    await screen.findByText('Someone else changed these grants');
    fireEvent.click(screen.getByRole('button', { name: 'Discard changes' }));

    expect(await screen.findByText('PRJ-A')).not.toBeNull();
    expect(screen.queryByText('PRJ-B')).toBeNull();
    expect(screen.queryByTestId('grants-unsaved')).toBeNull();
    expect(screen.queryByTestId('grants-conflict')).toBeNull();
  });
});
