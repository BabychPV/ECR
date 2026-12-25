import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router-dom';
import { MethodologyVersionsPage } from '@/pages/admin/MethodologyVersionsPage';
import { holdWrites, renderKeepMounted, settle } from '@/test/closedDialogProbe';
import { gateReads, probeThreeWindows } from '@/test/stillOpenProbe';

/**
 * B149: the methodology versions screen dialogs that have closed (still in the DOM) or are still waiting for a re-read do not send
 * the request a second time. Probe on the REAL page (the dialog owner), the write is held by the test, the re-read is a gate.
 *
 * - «New version» (the «reset after success» group) — window 2: `await invalidateQueries(versionsOf)`,
 *   `if (create.isPending) return`; window 3: the version number was reset → `disabled`. CLOSED, one `POST …/versions`.
 * - «Publish» (the same group) — window 2: `if (publish.isPending) return`; window 3: the reason and date were reset →
 *   `disabled` (target `publishing?.versionId ?? 0` is no longer reachable). CLOSED, one `POST …/versions/10/publish`.
 *
 * F13 (base 0c1ec8ad9): «New version» and «Publish», closed WITHOUT a write, were OPEN — the dialogs are always mounted,
 * «Cancel» does not reset the fields, the closed `Modal`'s button sent `POST …/versions` / `POST …/publish`. Guard in the handlers
 * (`!creating ||`, `publishing === null ||`); without it the corresponding «closed without write» test is red.
 */

vi.mock('@/features/methodologies/MethodologyContentPanels', () => ({
  MethodologyBindingsPanel: () => null,
  MethodologyModesForm: () => null,
}));

const Version = {
  id: 10,
  versionNumber: '1.0',
  status: 'Draft',
  isEditable: true,
  effectiveFrom: null,
  numericMode: 'Strict',
  calendarMode: 'Actual',
  traceLevel: 'Off',
  createdByUserId: 1,
  level: 'Configuration',
  engine: 'Script',
};

function read(url: string): unknown {
  if (url.endsWith('/api/v1/me')) {
    return {
      userId: 1,
      userName: 'tester',
      language: 'en',
      permissions: ['Calculation.EditFormula', 'Calculation.Publish', 'Calculation.View'],
      isSimulation: false,
      denies: [],
      grants: {},
      mustChangePassword: false,
      simulatedForUserId: null,
    };
  }
  if (url.endsWith('/api/v1/methodologies/1/versions')) return [Version];
  if (url.includes('/publications')) return { items: [], part: null };

  return [];
}

function show(): void {
  renderKeepMounted(
    <Routes>
      <Route path="/admin/methodologies/:id/versions" element={<MethodologyVersionsPage />} />
      <Route path="/admin/methodologies/:id/versions/:vid/script" element={<div data-testid="script-editor-route" />} />
    </Routes>,
    '/admin/methodologies/1/versions',
  );
}

const dialogOpen = (name: string) => (): boolean => screen.queryByRole('dialog', { name }) !== null;

/*
 * ⛔ Rule 386 / F13: the probe was flaky under load. The cause — cold lazy chunks of the page (the dialog date field
 * «Publish», the publications and trace panels): the first `import()` under load
 * ate the `findBy` budget and the test limit. Warm-up — before the tests; the page then takes them through the same `lazy()`.
 */
beforeAll(async () => {
  await Promise.all([
    import('@/shared/dates/DateInputWithStyles'),
    import('@/features/methodologies/MethodologyPublicationsPanel'),
    import('@/features/methodologies/TraceStepsPanel'),
  ]);
}, 60_000);

afterEach(() => {
  vi.unstubAllGlobals();
});

// ⚠ Budget 30 s (as `AppLayout.navbarCollapse`): three probe windows with a 300 ms pause before window 3 on a page with
// several lazy panels. Under a full vitest in parallel with a .NET build «Remove formula» exceeded 15 s (F13).
// ✎ B145: limit 30 → 90 s. The wait is dialog rendering in jsdom (CPU), without fixed pauses: windows are opened by
// controlled gates (holdWrites/gateReads). Separately «Remove formula» takes 3.0–3.5 s; in a full Windows run under
// load >30 s (18.11). 90 s ≈ 26× the isolated measurement.
describe('B149: MethodologyVersionsPage — один запит на відкриття діалогу', { timeout: 90_000 }, () => {
  it('«New version»: один POST …/versions у всіх трьох вікнах', async () => {
    // ⚠ The response is a version with the `Formulas` engine: a script version leads to another screen (the script editor), and the dialog would vanish from
    // the tree together with the page — the «closed, button still in DOM» probe would not survive that.
    const server = holdWrites({
      read,
      write: () => ({ body: { ...Version, id: 11, versionNumber: '2.0', engine: 'Formulas' } }),
    });
    const gate = gateReads();
    show();

    fireEvent.click(await screen.findByRole('button', { name: '⟦methodologies.newVersion⟧' }));
    const dialog = await screen.findByRole('dialog', { name: '⟦methodologies.newVersionTitle⟧' });
    fireEvent.change(within(dialog).getByLabelText('⟦methodologies.versionNumber⟧'), { target: { value: '2.0' } });
    const create = within(dialog).getByRole('button', { name: '⟦methodologies.createVersion⟧' });

    await probeThreeWindows({
      server,
      gate,
      button: () => create,
      isOpen: dialogOpen('⟦methodologies.newVersionTitle⟧'),
      expected: ['POST /api/v1/methodologies/1/versions'],
      awaitedRead: '/api/v1/methodologies/1/versions',
      afterClose: 'detached',
    });
    expect(await screen.findByTestId('script-editor-route')).toBeTruthy();
  });

  it('«Publish»: один POST …/versions/10/publish у всіх трьох вікнах', async () => {
    const server = holdWrites({
      read,
      write: () => ({
        body: {
          methodologyVersionId: 10,
          previousVersionId: null,
          numeric: { before: 'Strict', after: 'Strict' },
          calendar: { before: 'Actual', after: 'Actual' },
          changes: [],
          warnings: [],
        },
      }),
    });
    const gate = gateReads();
    const user = userEvent.setup();
    show();

    await screen.findByTestId('script-versions');
    fireEvent.click(screen.getAllByRole('button', { name: '⟦methodologies.publish⟧' })[0] as HTMLElement);
    const dialog = await screen.findByRole('dialog', { name: '⟦methodologies.publishTitle⟧' });
    fireEvent.change(within(dialog).getByLabelText('⟦methodologies.reason⟧'), { target: { value: 'Новий коефіцієнт' } });
    await user.type(await within(dialog).findByLabelText('⟦methodologies.effectiveFrom⟧', {}, { timeout: 10_000 }), '2026-01-01');
    const publish = within(dialog).getByRole('button', { name: '⟦methodologies.publish⟧' });
    await waitFor(() => {
      expect(publish).toHaveProperty('disabled', false);
    });

    await probeThreeWindows({
      server,
      gate,
      button: () => publish,
      isOpen: dialogOpen('⟦methodologies.publishTitle⟧'),
      expected: ['POST /api/v1/methodologies/1/versions/10/publish'],
      awaitedRead: '/api/v1/methodologies/1/versions',
    });
    expect(server.bodies[0]).toEqual({ changeReason: 'Новий коефіцієнт', effectiveFrom: '2026-01-01' });
  });

  it('«New version»: номер введено, вікно закрито без запису — кнопка закритого вікна нічого не шле', async () => {
    const server = holdWrites({ read });
    show();

    fireEvent.click(await screen.findByRole('button', { name: '⟦methodologies.newVersion⟧' }));
    const dialog = await screen.findByRole('dialog', { name: '⟦methodologies.newVersionTitle⟧' });
    fireEvent.change(within(dialog).getByLabelText('⟦methodologies.versionNumber⟧'), { target: { value: '2.0' } });
    const create = within(dialog).getByRole('button', { name: '⟦methodologies.createVersion⟧' });
    await waitFor(() => {
      expect(create).toHaveProperty('disabled', false);
    });

    fireEvent.keyDown(dialog, { key: 'Escape' });

    // ✎ G1 (tester 06.12): Esc with input asks «Discard unsaved changes?» — here the answer is «Discard».

    discardIfAsked();
    await waitFor(() => {
      expect(dialogOpen('⟦methodologies.newVersionTitle⟧')()).toBe(false);
    });
    expect(create.isConnected).toBe(true);
    fireEvent.click(create);
    await settle();
    expect(server.sent).toEqual([]);
  });

  it('«Publish»: причину й дату введено, вікно закрито без запису — кнопка закритого вікна нічого не шле', async () => {
    const server = holdWrites({ read });
    const user = userEvent.setup();
    show();

    await screen.findByTestId('script-versions');
    fireEvent.click(screen.getAllByRole('button', { name: '⟦methodologies.publish⟧' })[0] as HTMLElement);
    const dialog = await screen.findByRole('dialog', { name: '⟦methodologies.publishTitle⟧' });
    fireEvent.change(within(dialog).getByLabelText('⟦methodologies.reason⟧'), { target: { value: 'Новий коефіцієнт' } });
    await user.type(await within(dialog).findByLabelText('⟦methodologies.effectiveFrom⟧', {}, { timeout: 10_000 }), '2026-01-01');
    const publish = within(dialog).getByRole('button', { name: '⟦methodologies.publish⟧' });
    await waitFor(() => {
      expect(publish).toHaveProperty('disabled', false);
    });

    fireEvent.keyDown(dialog, { key: 'Escape' });

    // ✎ G1 (tester 06.12): Esc with input asks «Discard unsaved changes?» — here the answer is «Discard».

    discardIfAsked();
    await waitFor(() => {
      expect(dialogOpen('⟦methodologies.publishTitle⟧')()).toBe(false);
    });
    expect(publish.isConnected).toBe(true);
    fireEvent.click(publish);
    await settle();
    expect(server.sent).toEqual([]);
  });
});

/** Dialog shell (`dialogGuard.tsx`): after Esc with input — a question; «Discard» closes the window. */
function discardIfAsked(): void {
  const discard = screen.queryByTestId('dialog-discard-confirm');
  if (discard !== null) fireEvent.click(discard);
}
