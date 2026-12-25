import { afterEach, describe, expect, it, vi } from 'vitest';
import { render, screen, waitFor, within, fireEvent } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { MemoryRouter } from 'react-router-dom';
import { loadCatalog } from '@/shared/i18n';
import { testTheme } from '@/test/render';
import { summary, SummaryUrl } from './bindingFixtures';

/**
 * A failure of the auxiliary reference made the `Select` list EMPTY — and stayed silent
 * (directive No. 15, §0, `L10`: "no permission" ≠ "empty" ≠ "server refused").
 *
 * ⛔ The sources were assembled through `?? []` — lists from which a person
 * READS A FACT ABOUT THE WORLD:
 *
 * 1. `GET /api/v1/column-defs/search` feeds the column choice in TWO dialogs —
 *    required inputs and bindings. An empty list reads as "there is no such
 *    column in the templates"; a search by name then answers "nothing
 *    found" to any query. The configurator goes to check whether the
 *    template version is published — instead of repeating the request.
 *
 * ⚠ Every case has a MIRROR "everything arrived": otherwise it could be "fixed"
 * forever with a hidden `Select`, and the first case would stay green.
 */

const Strings: Record<string, string> = {
  'methodologies.requiredInputs': 'Required inputs',
  'methodologies.addRequiredInput': 'Add required input',
  'methodologies.columnDefId': 'Column',
  'methodologies.severity': 'Severity',
  'methodologies.severityBlock': 'Block',
  'methodologies.severityWarn': 'Warn',
  'methodologies.hint': 'Hint',
  'methodologies.bindings': 'Bindings',
  'methodologies.addBinding': 'Add binding',
  'methodologies.outputCode': 'Output',
  'methodologies.matchJson': 'Match',
  'methodologies.active': 'Active',
  'methodologies.code': 'Code',
  'methodologies.save': 'Save',
  'state.errorTitle': 'The request failed',
  'state.emptyTitle': 'Nothing here yet',
  'common.retry': 'Retry',
  'common.loading': 'Loading…',
};

/**
 * ⚠ The detail is shown only with `messageKey` (human decision about language,
 * `problemText.ts`). Without it the assertion about the refusal text would be green on
 * any code — the banner would simply have nothing to show.
 */
function refusal(detail: string, correlationId: string): Record<string, unknown> {
  return {
    type: 'about:blank',
    title: 'Internal Server Error',
    status: 500,
    detail,
    errorCode: 'ECR-SYS-0500',
    correlationId,
    messageKey: 'err.ECR-SYS-0500.unexpected',
  };
}

const ColumnsRefusal = refusal('перелік колонок прочитати не вдалося', 'cid-columns-1');

const columnResults = [
  {
    id: 42,
    code: 'VOL',
    headerL10n: { values: { en: 'Volume extracted' } },
    tableDefId: 1,
    tableCode: 'TBL',
    sheetDefId: 1,
    sheetCode: 'SHEET',
    templateVersionId: 1,
  },
];

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: {
      'Content-Type': status >= 400 ? 'application/problem+json' : 'application/json',
    },
  });
}

/** A server where exactly one reference fails — or none. */
function mockApi(fails: 'columns' | 'nothing'): void {
  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);

      if (url.includes('/ui-strings/')) {
        return json({ languageCode: 'en', revision: 1, strings: Strings });
      }

      if (url.includes('/api/v1/column-defs/search')) {
        return fails === 'columns' ? json(ColumnsRefusal, 500) : json({ items: columnResults, part: null });
      }

      // The panel's own list ALWAYS arrives: what is verified is the failure
      // of the auxiliary reference, not an empty panel.
      if (url.endsWith(SummaryUrl)) {
        return json(summary(0, []));
      }
      if (url.includes('/api/v1/methodologies/1/')) {
        return json([]);
      }

      throw new Error(`Немає мока для ${url}`);
    }),
  );
}

type Panel = 'requiredInputs' | 'bindings';

async function show(panel: Panel): Promise<void> {
  await loadCatalog('en', 'public');
  await loadCatalog('en', 'private');

  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const panels = await import('../MethodologyContentPanels');

  const body =
    panel === 'requiredInputs' ? (
      <panels.MethodologyRequiredInputsPanel methodologyId={1} versionId={2} editable />
    ) : (
      <panels.MethodologyBindingsPanel methodologyId={1} editable />
    );

  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider client={client}>
        <MemoryRouter>{body}</MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );
}

/**
 * ⚠ A 30 s ceiling, not "as much as you can spare": a check that fails for six minutes
 * costs more than it helps. The panel in jsdom comes up in seconds.
 */
const SlowEnvTimeout = 30_000;

/**
 * Wait ceiling of the ASSERTION ITSELF — deliberately lower than the test ceiling.
 *
 * ⛔ When they are equal, `waitFor` does not manage to compose its own failure: the test fails
 * earlier, with "Test timed out in 30000ms", and the cause disappears. A check that on
 * broken code says only "slow" does not name WHAT exactly is broken.
 */
const AssertTimeout = 10_000;

/**
 * Opens the panel dialog and returns the dialog ITSELF.
 *
 * ⚠ Everything is searched `within(dialog)`: there may be two `role="alert"` in the document —
 * the dialog banner and the panel's own banner — and `screen.getByRole('alert')` would fail
 * with "Found multiple elements". With a modal open the person sees only its
 * content, so the test looks at the same place.
 */
async function openDialog(addButton: string): Promise<HTMLElement> {
  fireEvent.click(await screen.findByRole('button', { name: addButton }, { timeout: SlowEnvTimeout }));

  return screen.findByRole('dialog', {}, { timeout: SlowEnvTimeout });
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('MethodologyContentPanels: відмова довідника ≠ «нічого не заведено»', () => {
  it(
    'обов’язкові входи: пошук колонок відмовив — причина в діалозі, вибору колонки НЕМАЄ',
    async () => {
      mockApi('columns');
      await show('requiredInputs');

      const dialog = await openDialog('Add required input');
      const alert = await waitFor(() => within(dialog).getByRole('alert'), {
        timeout: AssertTimeout,
      });

      expect(alert.textContent ?? '').toContain('перелік колонок прочитати не вдалося');
      expect(alert.textContent ?? '').toContain('ECR-SYS-0500');
      expect(alert.textContent ?? '').toContain('cid-columns-1');

      // ⛔ Main point: an empty list that reads as "no columns"
      // must NOT be on screen AT ALL.
      expect(within(dialog).queryByLabelText('Column')).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'обов’язкові входи: колонки приїхали — вибір доступний, банера немає',
    async () => {
      mockApi('nothing');
      await show('requiredInputs');

      const dialog = await openDialog('Add required input');

      // ⚠ Exactly `disabled === false`: the presence of a field does not yet mean the data
      // arrived — while the request is in flight the field exists but is unavailable.
      await waitFor(
        () => {
          expect(within(dialog).getByLabelText('Column')).toHaveProperty('disabled', false);
        },
        { timeout: AssertTimeout },
      );

      expect(within(dialog).queryByRole('alert')).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'прив’язки: пошук колонок відмовив — причина в діалозі, вибору колонки НЕМАЄ',
    async () => {
      mockApi('columns');
      await show('bindings');

      const dialog = await openDialog('Add binding');
      const alert = await waitFor(() => within(dialog).getByRole('alert'), {
        timeout: AssertTimeout,
      });

      expect(alert.textContent ?? '').toContain('перелік колонок прочитати не вдалося');
      expect(alert.textContent ?? '').toContain('cid-columns-1');
      expect(within(dialog).queryByLabelText('Column')).toBeNull();
    },
    SlowEnvTimeout,
  );

  it(
    'прив’язки: колонки приїхали — вибір доступний, банера немає',
    async () => {
      mockApi('nothing');
      await show('bindings');

      const dialog = await openDialog('Add binding');

      await waitFor(
        () => {
          expect(within(dialog).getByLabelText('Column')).toHaveProperty('disabled', false);
        },
        { timeout: AssertTimeout },
      );

      expect(within(dialog).queryByRole('alert')).toBeNull();
    },
    SlowEnvTimeout,
  );
});
