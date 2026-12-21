import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { vi } from 'vitest';
import { CreateMappingModal } from '@/features/mapping/CreateMappingModal';
import { testTheme } from '@/test/render';

/**
 * "Check" next to the mapping path field (`FR-13.17`).
 *
 * ⛔ What exactly is checked, and why none of it is visible from the screen:
 *  1. **Permission.** There is no button without `Integration.Manage` - the same permission that
 *     the server requires on `POST /data-sources/{id}/probe`.
 *  2. **`hasValue: true`** takes the probe to the end: value, unit,
 *     timestamp and quality - everything that came from the real source.
 *  3. **`hasValue: false`** is NOT emptiness without explanation: the path
 *     is confirmed by the catalog, there are just no points in the probe window.
 *  4. **`404` with hints** - a clickable list that substitutes the
 *     value back into the path field; an empty list (`L10`) does not render the block.
 *  5. **`503`/`502`** - a state of the SOURCE, not a form error: under the path field
 *     it would read as "you entered the wrong thing", although it cannot be fixed
 *     in the field.
 *  6. **`422`** is shown under the field - as an ordinary request refusal.
 */

const DataSourceId = 7;

interface ProbeCall {
  readonly path: string;
}

const probeCalls: ProbeCall[] = [];
let meCalls = 0;

/** What the server returns for the probe; set by each test separately. */
let respond: (path: string) => Response = () => probeOk({ hasValue: false });

function json(body: unknown, status: number): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });
}

/** `200` in the shape of the `SourcePathProbeResult` contract. */
function probeOk(partial: {
  hasValue: boolean;
  valueNumeric?: string | null;
  valueString?: string | null;
  unitSymbol?: string | null;
  timestamp?: string | null;
  quality?: string | null;
}): Response {
  return json(
    {
      path: 'Plant/Unit1|CO2',
      hasValue: partial.hasValue,
      valueNumeric: partial.valueNumeric ?? null,
      valueString: partial.valueString ?? null,
      unitSymbol: partial.unitSymbol ?? null,
      timestamp: partial.timestamp ?? null,
      quality: partial.quality ?? null,
    },
    200,
  );
}

/** A refusal sentence localized by the server - shown only by `messageKey`. */
const OutageDetail = 'Data source "PI-MAIN" is unavailable, so the probe could not run. Try again later.';

/** `503`/`502` in the shape in which `ExceptionHandlingMiddleware` returns them. */
function outage(status: number, errorCode: string): Response {
  return json(
    {
      title: 'Source unavailable',
      status,
      detail: OutageDetail,
      errorCode,
      correlationId: 'cid-test',
      messageKey: 'err.ECR-INT-0503.probeUnavailable',
      code: 'PI-MAIN',
      timeoutSeconds: 10,
    },
    status,
  );
}

const NotFoundDetail = 'The path "Plant/Unit1|CO3" was not found in data source "PI-MAIN". Check the suggested names.';

/** `404` with hints of the nearest names - the same composition as `ProbeSourcePathHandler`. */
function notFound(suggestions: readonly string[]): Response {
  return json(
    {
      title: 'Path not found',
      status: 404,
      detail: NotFoundDetail,
      errorCode: 'ECR-INT-0404',
      correlationId: 'cid-test',
      messageKey: 'err.ECR-INT-0404.sourcePathNotFound',
      path: 'Plant/Unit1|CO3',
      code: 'PI-MAIN',
      suggestions,
    },
    404,
  );
}

const InvalidDetail = 'A probe path is required, from 1 to 500 characters.';

/** `422` - the probe path failed validation (`ProbeSourcePathHandler.MaxPathLength`). */
function invalid(): Response {
  return json(
    {
      title: 'Invalid request',
      status: 422,
      detail: InvalidDetail,
      errorCode: 'ECR-REQ-0422',
      correlationId: 'cid-test',
      messageKey: 'err.ECR-REQ-0422.probePathInvalid',
      code: null,
    },
    422,
  );
}

function stubFetch(permissions: readonly string[]): void {
  probeCalls.length = 0;
  meCalls = 0;

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: string, init?: RequestInit) => {
      const url = new URL(String(input), 'http://localhost');

      if (url.pathname === '/api/v1/me') {
        meCalls += 1;

        return json(
          { userId: 1, userName: 'tester', language: 'en', permissions, isSimulation: false },
          200,
        );
      }

      if (url.pathname === `/api/v1/data-sources/${DataSourceId}/probe` && init?.method === 'POST') {
        const body = JSON.parse(String(init.body)) as { path: string };
        probeCalls.push({ path: body.path });

        return respond(body.path);
      }

            // The PI AF catalog is rendered in the same form - an empty page,
            // so that the catalog button does not interfere with the probe.
      if (url.pathname === `/api/v1/data-sources/${DataSourceId}/catalog`) {
        return json({ items: [], nextCursor: null }, 200);
      }

      return json({ id: 1 }, 200);
    }),
  );
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <CreateMappingModal
          sourceEntityId={5}
          dataSourceId={DataSourceId}
          opened
          onClose={() => {}}
          onCreated={() => {}}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const ProbeLabel = '⟦mapping.probeAction⟧';
const RetryLabel = '⟦common.retry⟧';
const FieldLabel = '⟦mapping.createField⟧';

async function settle(): Promise<void> {
  await act(async () => {
    await new Promise((resolve) => {
      setTimeout(resolve, 0);
    });
  });
}

/** Types the path into the field and runs the probe. */
async function runProbe(path: string): Promise<void> {
  const field = await screen.findByLabelText(FieldLabel);
  fireEvent.change(field, { target: { value: path } });
  fireEvent.click(screen.getByRole('button', { name: ProbeLabel }));
}

beforeEach(() => {
  respond = () => probeOk({ hasValue: false });
});

afterEach(() => {
  vi.unstubAllGlobals();
  cleanup();
});

describe('Проба шляху мапінгу (ФВ-13.17)', () => {
  it('кнопка є з правом Integration.Manage і зникає без нього', async () => {
    stubFetch(['Integration.Manage']);
    show();

    expect(await screen.findByRole('button', { name: ProbeLabel })).toBeDefined();

    cleanup();
    stubFetch([]);
    show();

        // ⛔ Mutation proof: if the permission is not checked, the button appears even
        // BEFORE the profile arrives (and stays without it) - this line goes red.
    await waitFor(() => {
      expect(meCalls).toBe(1);
    });
    await settle();

    expect(screen.queryByRole('button', { name: ProbeLabel })).toBeNull();
  });

  it('порожній шлях — кнопка неактивна, проби немає', async () => {
    stubFetch(['Integration.Manage']);
    show();

    const button = await screen.findByRole('button', { name: ProbeLabel });
    expect((button as HTMLButtonElement).disabled).toBe(true);

    fireEvent.click(button);
    await settle();

    expect(probeCalls).toHaveLength(0);
  });

  it('hasValue: true — значення, одиниця, мітка часу й якість', async () => {
    stubFetch(['Integration.Manage']);
    respond = () =>
      probeOk({
        hasValue: true,
        valueNumeric: '12.4',
        unitSymbol: 't/h',
        timestamp: '2026-09-19T18:51:58Z',
        quality: 'Good',
      });

    show();
    await runProbe('Plant/Unit1|CO2');

    await waitFor(() => {
      expect(document.querySelector('[data-probe-state="value"]')).not.toBeNull();
    });

    expect(screen.getByText(/12\.4/)).toBeDefined();
    expect(screen.getByText(/t\/h/)).toBeDefined();
    expect(screen.getByText(/Good/)).toBeDefined();
    expect(document.querySelector('time[datetime="2026-09-19T18:51:58Z"]')).not.toBeNull();

    expect(probeCalls[0]?.path).toBe('Plant/Unit1|CO2');
  });

  it('hasValue: false — «даних немає», а не порожній чи хибний результат', async () => {
    stubFetch(['Integration.Manage']);
    respond = () => probeOk({ hasValue: false });

    show();
    await runProbe('Plant/Unit1|Idle');

    await waitFor(() => {
      expect(document.querySelector('[data-probe-state="no-data"]')).not.toBeNull();
    });

        // ⛔ Mirror proof: the text explains exactly WHAT happened (the path exists, there are
        // no points), not stays silent and not shows a generic error.
    expect(screen.getByText('⟦mapping.probeNoData⟧')).toBeDefined();
    expect(document.querySelector('[data-probe-state="value"]')).toBeNull();
    expect(document.querySelector('[data-probe-state="unavailable"]')).toBeNull();
    expect(document.querySelector('[data-probe-state="not-found"]')).toBeNull();
  });

  it('404 із підказками — перелік клікабельний і підставляє значення в поле', async () => {
    stubFetch(['Integration.Manage']);
    respond = () => notFound(['CO2', 'CO', 'CO2Flow']);

    show();
    await runProbe('Plant/Unit1|CO3');

    await waitFor(() => {
      expect(document.querySelector('[data-probe-state="not-found"]')).not.toBeNull();
    });

    expect(screen.getByText(NotFoundDetail)).toBeDefined();

    const suggestion = screen.getByRole('button', { name: 'CO2' });
    fireEvent.click(suggestion);

        // ⛔ Mutation proof: a click that substitutes nothing leaves the field with
        // the old (wrong) path - this line goes red.
    await waitFor(() => {
      expect((screen.getByLabelText(FieldLabel) as HTMLInputElement).value).toBe('CO2');
    });
  });

  it('404 без підказок (L10) — блок підказок не малюється', async () => {
    stubFetch(['Integration.Manage']);
    respond = () => notFound([]);

    show();
    await runProbe('Plant/Unit1|Ghost');

    await waitFor(() => {
      expect(document.querySelector('[data-probe-state="not-found"]')).not.toBeNull();
    });

    expect(document.querySelector('[data-probe-suggestions]')).toBeNull();
  });

  it('503 — стан «джерело не відповідає», а не помилка під полем', async () => {
    stubFetch(['Integration.Manage']);
    respond = () => outage(503, 'ECR-INT-0503');

    show();
    await runProbe('Plant/Unit1|CO2');

    await waitFor(() => {
      expect(document.querySelector('[data-probe-state="unavailable"]')).not.toBeNull();
    });

    expect(screen.getByText(OutageDetail)).toBeDefined();

        // ⛔ Mutation proof: showing it as a field error would put
        // `aria-invalid="true"` and an error description on it - both lines below go red.
    const field = screen.getByLabelText(FieldLabel);
    expect(field.getAttribute('aria-invalid')).toBe('false');
    expect(field.getAttribute('aria-describedby')).toBeNull();
    expect(document.querySelector('[data-probe-state="not-found"]')).toBeNull();
    expect(document.querySelector('[data-probe-state="value"]')).toBeNull();

    const before = probeCalls.length;
    fireEvent.click(screen.getByRole('button', { name: RetryLabel }));

    await waitFor(() => {
      expect(probeCalls.length).toBeGreaterThan(before);
    });
  });

  it('502 — та сама подача: джерело відмовило в автентифікації', async () => {
    stubFetch(['Integration.Manage']);
    respond = () => outage(502, 'ECR-INT-0502');

    show();
    await runProbe('Plant/Unit1|CO2');

    await waitFor(() => {
      expect(document.querySelector('[data-probe-state="unavailable"]')).not.toBeNull();
    });

    expect(screen.getByRole('button', { name: RetryLabel })).toBeDefined();
    expect(screen.getByLabelText(FieldLabel).getAttribute('aria-invalid')).toBe('false');
  });

  it('422 — показано під полем шляху', async () => {
    stubFetch(['Integration.Manage']);
    respond = () => invalid();

    show();
    await runProbe('x'.repeat(600));

    await waitFor(() => {
      expect(screen.getByText(InvalidDetail)).toBeDefined();
    });

    expect(screen.getByText('ECR-REQ-0422')).toBeDefined();
    expect(document.querySelector('[data-probe-state="unavailable"]')).toBeNull();
    expect(document.querySelector('[data-probe-state="not-found"]')).toBeNull();
  });
});
