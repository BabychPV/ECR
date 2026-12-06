import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Route, Routes } from 'react-router-dom';
import { MethodologyVersionsPage } from '@/pages/admin/MethodologyVersionsPage';
import { holdWrites, renderKeepMounted, settle } from '@/test/closedDialogProbe';
import { gateReads, probeThreeWindows } from '@/test/stillOpenProbe';

/**
 * B149: діалоги екрана версій методології, що закрилися (ще в DOM) або ще чекають перечитування, не шлють
 * запит удруге. Зонд на СПРАВЖНІЙ сторінці (власник діалогів), запис тримає тест, перечитування — ворота.
 *
 * - «New version» (група «скидання після успіху») — вікно 2: `await invalidateQueries(versionsOf)`,
 *   `if (create.isPending) return`; вікно 3: номер версії скинуто → `disabled`. ЗАКРИТО, один `POST …/versions`.
 * - «Publish» (та сама група) — вікно 2: `if (publish.isPending) return`; вікно 3: причину й дату скинуто →
 *   `disabled` (ціль `publishing?.versionId ?? 0` уже не досяжна). ЗАКРИТО, один `POST …/versions/10/publish`.
 *
 * F13 (база 0c1ec8ad9): «New version» і «Publish», закриті БЕЗ запису, були ВІДКРИТІ — діалоги змонтовані завжди,
 * «Cancel» поля не скидає, кнопка закритого `Modal` слала `POST …/versions` / `POST …/publish`. Захист в обробниках
 * (`!creating ||`, `publishing === null ||`); без нього — червоний відповідний тест «закрито без запису».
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
 * ⛔ Правило 386 / F13: зонд плавав під навантаженням. Причина — холодні ліниві чанки сторінки (поле дати діалогу
 * «Publish», панелі публікацій і трасування): перше `import()` під навантаженням
 * з'їдало бюджет `findBy` і межу тесту. Прогрів — до тестів; сторінка далі бере їх тим самим `lazy()`.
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

// ⚠ Бюджет 30 с (як `AppLayout.navbarCollapse`): три вікна зонда з паузою 300 мс перед вікном 3 на сторінці з
// кількома лінивими панелями. Під повним vitest паралельно зі збіркою .NET «Remove formula» перевищив 15 с (F13).
// ✎ B145: межа 30 → 90 с. Очікування — рендер діалогів у jsdom (CPU), без фіксованих пауз: вікна відкриваються
// керованими воротами (holdWrites/gateReads). Окремо «Remove formula» 3.0–3.5 с; у повному прогоні Windows під
// навантаженням >30 с (18.11). 90 с ≈ 26× окремого заміру.
describe('B149: MethodologyVersionsPage — один запит на відкриття діалогу', { timeout: 90_000 }, () => {
  it('«New version»: один POST …/versions у всіх трьох вікнах', async () => {
    // ⚠ Відповідь — версія з рушієм `Formulas`: версія-скрипт веде на інший екран (редактор скрипта), і діалог зникав би з
    // дерева разом зі сторінкою — зонд «закрито, кнопка ще в DOM» цього не пережив би.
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

    // ✎ G1 (тестер 06.12): Esc із введеним питає «Discard unsaved changes?» — тут відповідь «Discard».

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

    // ✎ G1 (тестер 06.12): Esc із введеним питає «Discard unsaved changes?» — тут відповідь «Discard».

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

/** Оболонка діалогу (`dialogGuard.tsx`): після Esc із введеним — питання; «Discard» закриває вікно. */
function discardIfAsked(): void {
  const discard = screen.queryByTestId('dialog-discard-confirm');
  if (discard !== null) fireEvent.click(discard);
}
