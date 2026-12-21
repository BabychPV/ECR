import { describe, it, expect, vi, afterEach } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { SheetActions, effectiveGrant, meetsGrant } from '../SheetActions';

/**
 * F9 (`docs/build/UI-WALKTHROUGH.md`): "Submit" was shown by the sheet STATE,
 * while the neighbouring buttons were also shown by permission. An operator with a `Write` grant on a project
 * saw a blue "Submit" button, to which the server responds `ECR-ACCS-0403`.
 *
 * ⛔ What exactly the server checks (read, not assumed):
 * `SubmitSheetHandler` → `CanSubmitAsync` → `EditRules.CanSubmit` — the threshold is
 * `GrantLevel.Submit` (3); `ApproveSheetHandler` (which also handles rejection,
 * `approved: false`) → `CanApproveAsync` → `EditRules.CanApprove` — the threshold is
 * `GrantLevel.Approve` (4). There is NO named permission for these three
 * transitions: the decision is entirely at the grant level.
 *
 * ⚠ The tests below are not "the button is absent": each sets a condition under which the button
 * MUST be present, and a neighbouring one under which it must not — otherwise green would come out
 * even for a component that renders nothing.
 */

const SlowEnvTimeout = 400_000;

const DocumentId = 1;
const SheetDefId = 42;
const PeriodKey = 202601;
const ProjectId = 7;

/** The same key under which `DocumentPage` keeps the document summary. */
const SummaryKey = ['document', DocumentId, PeriodKey];

const Summary = {
  businessKey: 'DOC-1',
  createdAt: '2026-01-01T00:00:00Z',
  id: DocumentId,
  nameL10n: null,
  projectId: ProjectId,
  sheetCount: 1,
  sheetStates: { S1: 'Draft' },
};

function currentUser(options: {
  grants: Record<string, string>;
  denies?: string[];
  isSimulation?: boolean;
  extraPermissions?: string[];
}) {
  return {
    denies: options.denies ?? [],
    grants: options.grants,
    isSimulation: options.isSimulation ?? false,
    language: 'en',
    mustChangePassword: false,

    // ⚠ The recalculation permission is ALWAYS present: the "Recalculate" button serves as an anchor —
    // while it is on screen, the component has definitely rendered and the profile has arrived,
    // so the absence of "Submit" means precisely a grant decision, and not that the
    // test peeked before the first render.
    permissions: ['Document.View', 'Document.Reopen', ...(options.extraPermissions ?? [])],
    simulatedForUserId: null,
    userId: 9,
    userName: 'tester',
  };
}

function mockFetch(me: ReturnType<typeof currentUser>): void {
  // ✎ PB2-P2-2: "Approve"/"Reject" on a submitted sheet is decided by the server (`GET …/approver-edit`), not by the `/me` grant;
  // the stub answers as the server would for this grant (Approve threshold, prohibition, simulation).
  const canApproverEdit = !me.isSimulation && meetsGrant(effectiveGrant(me, ProjectId, SheetDefId), 'Approve');

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/approver-edit')) {
        return new Response(JSON.stringify({ canApproverEdit }), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      if (url.includes('/api/v1/me')) {
        return new Response(JSON.stringify(me), {
          status: 200,
          headers: { 'Content-Type': 'application/json' },
        });
      }

      throw new Error(`неочікуваний запит у тесті: ${url}`);
    }),
  );
}

/**
 * Renders the panel the way `DocumentPage` does: the document summary is already
 * in the cache under its key.
 *
 * @param options.seedSummary `false` — the cache is empty (the "refusal is
 * closed, not open" check).
 */
function show(options: {
  grants: Record<string, string>;
  denies?: string[];
  isSimulation?: boolean;
  extraPermissions?: string[];
  state: string;
  seedSummary?: boolean;
}): void {
  mockFetch(currentUser(options));

  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  if (options.seedSummary !== false) client.setQueryData(SummaryKey, Summary);

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <SheetActions
          documentId={DocumentId}
          sheetDefId={SheetDefId}
          periodKey={PeriodKey}
          state={options.state}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/** An active "Submit" button — not a disabled explanatory one (`F-17`). */
function activeSubmit(): HTMLElement | null {
  return (
    screen
      .queryAllByRole('button', { name: /submit/i })
      .find((button) => button.getAttribute('aria-disabled') !== 'true') ?? null
  );
}

/** Waits for the anchor and returns control once the profile has been applied. */
async function anchor(): Promise<void> {
  await screen.findByRole('button', { name: /recalculate/i }, { timeout: SlowEnvTimeout });
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('effectiveGrant: дзеркало EditRules.Effective для аркуша', () => {
  const me = (grants: Record<string, string>, denies: string[] = []) =>
    currentUser({ grants, denies });

  it('немає жодного гранта — None', () => {
    expect(effectiveGrant(me({}), ProjectId, SheetDefId)).toBe('None');
  });

  it('грант на проєкт — він і діє', () => {
    expect(effectiveGrant(me({ 'Project:7': 'Write' }), ProjectId, SheetDefId)).toBe('Write');
  });

  it('грант на аркуш перекриває грант на проєкт — навіть УНИЗ', () => {
    // ⛔ Precisely downward: "the narrowest declared wins" is a way to NARROW
    // permissions pointwise, not only to widen them. A "take the maximum" implementation
    // would look right on widening and silently break here.
    const grant = effectiveGrant(me({ 'Project:7': 'Manage', 'Sheet:42': 'Read' }), ProjectId, SheetDefId);

    expect(grant).toBe('Read');
  });

  it('S2: грант на аркуш без гранта на проєкт документа — None', () => {
    // ⛔ Mutation proof: remove the project precondition in `effectiveGrant` — here
    // it will be 'Approve' ("sheet S from project A" would show the button in project B).
    expect(effectiveGrant(me({ 'Project:8': 'Read', 'Sheet:42': 'Approve' }), ProjectId, SheetDefId)).toBe('None');
  });

  it('S2: грант на проєкт рівня None чи невідомого — не передумова', () => {
    expect(effectiveGrant(me({ 'Project:7': 'None', 'Sheet:42': 'Approve' }), ProjectId, SheetDefId)).toBe('None');
    expect(effectiveGrant(me({ 'Project:7': 'Superuser', 'Sheet:42': 'Approve' }), ProjectId, SheetDefId)).toBe('None');
  });

  it('S2: під видимим проєктом грант на аркуш ПІДНІМАЄ рівень', () => {
    expect(effectiveGrant(me({ 'Project:7': 'Read', 'Sheet:42': 'Approve' }), ProjectId, SheetDefId)).toBe('Approve');
  });

  it('явна заборона перемагає будь-який дозвіл (ФВ-6.6)', () => {
    const grant = effectiveGrant(me({ 'Project:7': 'Manage' }, ['Project:7']), ProjectId, SheetDefId);

    expect(grant).toBe('None');
  });

  it('заборона на АРКУШІ теж перемагає грант на проєкті', () => {
    const grant = effectiveGrant(me({ 'Project:7': 'Manage' }, ['Sheet:42']), ProjectId, SheetDefId);

    expect(grant).toBe('None');
  });

  it('невідома назва рівня — None, а не «пропустимо»', () => {
    expect(effectiveGrant(me({ 'Project:7': 'Superuser' }), ProjectId, SheetDefId)).toBe('None');
  });

  it('проєкт невідомий — None', () => {
    expect(effectiveGrant(me({ 'Project:7': 'Manage' }), null, SheetDefId)).toBe('None');
  });

  it('профіль без полів `grants`/`denies` — None, а не падіння', () => {
    // ⛔ The profile arrives over the network, and the type guarantees nothing here. A crash in
    // this function would take down the whole document header through the error boundary — exactly this
    // happened on the first full run (`renderFeedback.test.tsx`, whose
    // `/me` stub lacks these fields): "Cannot read properties of undefined
    // (reading 'includes')", and an error screen instead of the grid.
    const broken = { language: 'en', permissions: [], userId: 1 } as unknown as Parameters<
      typeof effectiveGrant
    >[0];

    expect(effectiveGrant(broken, ProjectId, SheetDefId)).toBe('None');
  });

  it('пороги: Write < Submit < Approve', () => {
    expect(meetsGrant('Write', 'Submit')).toBe(false);
    expect(meetsGrant('Submit', 'Submit')).toBe(true);
    expect(meetsGrant('Submit', 'Approve')).toBe(false);
    expect(meetsGrant('Approve', 'Approve')).toBe(true);
    expect(meetsGrant('Manage', 'Approve')).toBe(true);
  });
});

describe('SheetActions: «Submit» закрито тим самим порогом, що й у сервера', () => {
  it(
    'D-285: грант Write БЕЗ Document.Submit у /me — «Submit» активна (рішення за сервером: 403)',
    async () => {
      show({ grants: { 'Project:7': 'Write' }, state: 'Draft' });
      await anchor();

      // ⛔ Mutation proof: restore the `can(me, 'Document.Submit')` condition in
      // `canSubmit` — here it will be null. /me does not return project-level role permissions with
      // a scope, so the client does not refuse by itself: the server does (round4 test).
      // ✎ F-17 (disabled button for Write) removed by the coordinator's decision.
      expect(activeSubmit()).not.toBeNull();
      expect(screen.queryByTestId('submit-needs-grant')).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'D-285: грант Write + право Document.Submit — діюча кнопка «Submit»',
    async () => {
      show({
        grants: { 'Project:7': 'Write' },
        extraPermissions: ['Document.Submit'],
        state: 'Draft',
      });

      expect(
        await screen.findByRole('button', { name: /submit/i }, { timeout: SlowEnvTimeout }),
      ).toBeTruthy();
      expect(activeSubmit()).not.toBeNull();
      expect(screen.queryByTestId('submit-needs-grant')).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'D-285: грант Read + право Document.Submit — «Submit» немає (право не підіймає рівень)',
    async () => {
      show({
        grants: { 'Project:7': 'Read' },
        extraPermissions: ['Document.Submit'],
        state: 'Draft',
      });
      await anchor();

      expect(activeSubmit()).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'D-285: заборона на аркуш + Write + право — «Submit» немає',
    async () => {
      show({
        grants: { 'Project:7': 'Write' },
        denies: ['Sheet:42'],
        extraPermissions: ['Document.Submit'],
        state: 'Draft',
      });
      await anchor();

      expect(activeSubmit()).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'грант Submit — кнопка «Submit» на місці',
    async () => {
      show({ grants: { 'Project:7': 'Submit' }, state: 'Draft' });

      expect(
        await screen.findByRole('button', { name: /submit/i }, { timeout: SlowEnvTimeout }),
      ).toBeTruthy();
    },
    SlowEnvTimeout,
  );

  it(
    'грант Manage на проєкт, але Write на цей аркуш — «Submit» немає',
    async () => {
      // ✎ D-285: the client threshold is Write (the Document.Submit permission is checked by the server),
      // so we narrow the sheet to Read: the narrowest declared level wins.
      show({ grants: { 'Project:7': 'Manage', 'Sheet:42': 'Read' }, state: 'Draft' });
      await anchor();

      expect(activeSubmit()).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'симуляція «очима користувача» — «Submit» немає навіть із Manage',
    async () => {
      // ⚠ The same first step as on the server: `EditRules.CanSubmit`
      // starts with `profile.IsSimulation` → `SimulationReadOnly`.
      show({ grants: { 'Project:7': 'Manage' }, isSimulation: true, state: 'Draft' });
      await anchor();

      expect(screen.queryByRole('button', { name: /submit/i })).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'зведення документа ще не в кеші — «Submit» немає (відмова закрита)',
    async () => {
      show({ grants: { 'Project:7': 'Manage' }, state: 'Draft', seedSummary: false });
      await anchor();

      expect(screen.queryByRole('button', { name: /submit/i })).toBeNull();
    },
    SlowEnvTimeout,
  );
});

describe('SheetActions: «Approve»/«Reject» — поріг Approve, а не Submit', () => {
  it(
    'грант Submit на поданому аркуші — ані «Approve», ані «Reject»',
    async () => {
      show({ grants: { 'Project:7': 'Submit' }, state: 'Submitted' });
      await anchor();

      // ✎ PB2-P2-2: the threshold is now held by the server — the `/approver-edit` stub answers false for Submit;
      // the proof "buttons follow the server response" is `SheetActions.serverApprove.test.tsx`.
      expect(screen.queryByRole('button', { name: /approve/i })).toBeNull();
      expect(screen.queryByRole('button', { name: /reject/i })).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'грант Approve на поданому аркуші — обидві кнопки на місці',
    async () => {
      show({ grants: { 'Project:7': 'Approve' }, state: 'Submitted' });

      expect(
        await screen.findByRole('button', { name: /approve/i }, { timeout: SlowEnvTimeout }),
      ).toBeTruthy();
      expect(screen.getByRole('button', { name: /reject/i })).toBeTruthy();
    },
    SlowEnvTimeout,
  );

  it(
    'заборона на проєкт при гранті Manage — жодної кнопки робочого процесу',
    async () => {
      show({ grants: { 'Project:7': 'Manage' }, denies: ['Project:7'], state: 'Submitted' });
      await anchor();

      expect(screen.queryByRole('button', { name: /approve/i })).toBeNull();
      expect(screen.queryByRole('button', { name: /reject/i })).toBeNull();
    },
    SlowEnvTimeout,
  );
});

describe('SheetActions: «Return for edits» закрито правом І порогом Approve, як у сервера (P3 пермітів)', () => {
  const reopen = (): HTMLElement | null => screen.queryByRole('button', { name: /workflow\.reopen/ });

  it(
    'є Document.Reopen, але грант лише Submit — кнопки немає (сервер: 403 reopenDenied)',
    async () => {
      show({ grants: { 'Project:7': 'Submit' }, state: 'Approved' });
      await anchor();

      expect(reopen()).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'є Document.Reopen і грант Approve — кнопка є (поданий і затверджений)',
    async () => {
      show({ grants: { 'Project:7': 'Approve' }, state: 'Approved' });

      expect(await screen.findByRole('button', { name: /workflow\.reopen/ }, { timeout: SlowEnvTimeout })).toBeTruthy();
    },
    SlowEnvTimeout,
  );

  it(
    'симуляція чужими правами — кнопки немає, навіть із грантом Approve',
    async () => {
      show({ grants: { 'Project:7': 'Approve' }, state: 'Submitted', isSimulation: true });
      await anchor();

      expect(reopen()).toBeNull();
    },
    SlowEnvTimeout,
  );
});
