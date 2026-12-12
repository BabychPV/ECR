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

function serve(permissions: string[], steps: unknown[] = [{ key: 'collect' }]): string[] {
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

  it('розрахунок без потоку (порожній ланцюг) — /stream не питається, блоку немає', async () => {
    const paths = serve(['Integration.Manage', 'Calculation.ManageSourceBinding'], []);
    renderWithQuery(<StreamInputs subject={Subject} />);
    await waitFor(() => expect(paths.some((p) => p.endsWith('/calc-subjects/9/pipeline'))).toBe(true));
    expect(paths.some((p) => p.endsWith('/calc-subjects/9/stream'))).toBe(false);
    expect(document.querySelector('[data-stream-inputs]')).toBeNull();
  });
});
