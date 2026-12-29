import { afterEach, describe, expect, it, vi } from 'vitest';
import { waitFor } from '@testing-library/react';
import { renderWithQuery } from '@/test/render';
import type { CalcSubject } from '@/features/calcSubjects/api';
import { StreamInputs } from '../StreamInputs';

/**
 * Екран 7: «+ Add input from PI» — запис потоку, тож лише з тими правами, що й редагування потоку (SRC-4:
 * `Integration.Manage` і `Calculation.ManageSourceBinding`). Розрахунок без потоку `/stream` не питає.
 */
const Subject = { id: 9, code: 'FLARE_CALC', name: 'Flares', methodologyCode: 'FL-1', dataSourceCode: 'PI_AIR', isActive: true } as unknown as CalcSubject;

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });
}

function serve(permissions: string[], steps: unknown[] = [{ key: 'collect' }], lastSyncAt: string | null = null, lastStatus = 'Succeeded'): string[] {
  const paths: string[] = [];
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const path = new URL(String(input), 'http://localhost').pathname;
      paths.push(path);
      if (path.endsWith('/api/v1/me')) {
        return json({ denies: [], grants: {}, isSimulation: false, language: 'en', mustChangePassword: false, permissions, simulatedForUserId: null, userId: 1, userName: 't' });
      }
      if (path.endsWith('/calc-subjects/9/pipeline')) return json({ steps });
      if (path.endsWith('/calc-subjects/9/stream')) return json({ sourceEntityId: 5, dataSourceId: 3 });
      if (path.endsWith('/calc-subjects/9/sync-state')) return json({ subjectId: 9, lastStatus, lastSyncAt, sourceRows: 10330 });
      if (path.endsWith('/api/v1/data-sources')) return json([{ id: 3, code: 'PI_AIR', transport: 'PiSqlClient' }]);
      if (path.endsWith('/api/v1/sources')) return json([{ id: 5, code: 'FLARES_V', dataSourceId: 3, displayName: 'Flares view', lastRun: null }]);

      return json(null);
    }),
  );

  return paths;
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('StreamInputs', () => {
  it('обидва права — вхід видно і «Add input from PI» доступна', async () => {
    serve(['Integration.Manage', 'Calculation.ManageSourceBinding']);
    renderWithQuery(<StreamInputs subject={Subject} />);
    await waitFor(() => expect(document.querySelector('[data-add-stream-input="FLARE_CALC"]')).not.toBeNull());
    expect(document.querySelector('[data-stream-input="FLARES_V"]')).not.toBeNull();
  });

  it('лише Integration.Manage — без права прив’язки кнопки немає', async () => {
    serve(['Integration.Manage']);
    renderWithQuery(<StreamInputs subject={Subject} />);
    await waitFor(() => expect(document.querySelector('[data-stream-inputs="FLARE_CALC"]')).not.toBeNull());
    expect(document.querySelector('[data-add-stream-input]')).toBeNull();
  });

  it('fx-live-b72-meds AC-3: збору сутності немає, але синк потоку був — «Last read» показує час синку, не «never»', async () => {
    serve(['Integration.Manage', 'Calculation.ManageSourceBinding'], [{ key: 'collect' }], '2026-12-14T15:20:00Z');
    renderWithQuery(<StreamInputs subject={Subject} />);
    const row = await waitFor(() => {
      const found = document.querySelector('[data-stream-input="FLARES_V"]');
      expect(found).not.toBeNull();
      expect(found?.textContent).toContain('2026');
      return found;
    });
    expect(row?.textContent).not.toContain('never');
    expect(row?.textContent).not.toContain('sources.page.lastFailed');
  });

  it('F369: the time of a failed try is named so', async () => {
    serve(['Integration.Manage', 'Calculation.ManageSourceBinding'], [{ key: 'collect' }], '2026-12-14T15:20:00Z', 'Failed');
    renderWithQuery(<StreamInputs subject={Subject} />);
    await waitFor(() => expect(document.querySelector('[data-stream-input="FLARES_V"]')?.textContent).toMatch(/2026.*sources\.page\.lastFailed/));
  });

  it('fx-live-b72-meds AC-3: ні збору, ні синку — «never»', async () => {
    serve(['Integration.Manage', 'Calculation.ManageSourceBinding']);
    renderWithQuery(<StreamInputs subject={Subject} />);
    await waitFor(() => expect(document.querySelector('[data-stream-input="FLARES_V"]')).not.toBeNull());
    await waitFor(() => expect(document.querySelector('[data-stream-input="FLARES_V"]')?.textContent).toMatch(/never|sources\.never/i));
  });

  it('розрахунок без потоку (порожній ланцюг) — /stream не питається, блоку немає', async () => {
    const paths = serve(['Integration.Manage', 'Calculation.ManageSourceBinding'], []);
    renderWithQuery(<StreamInputs subject={Subject} />);
    await waitFor(() => expect(paths.some((p) => p.endsWith('/calc-subjects/9/pipeline'))).toBe(true));
    expect(paths.some((p) => p.endsWith('/calc-subjects/9/stream'))).toBe(false);
    expect(document.querySelector('[data-stream-inputs]')).toBeNull();
  });
});
