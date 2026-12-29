import { describe, it, expect, vi } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { JSX, ReactNode } from 'react';
import { EcrApiError } from '@/api/client';
import { AsyncBoundary } from '@/shared/ui/AsyncBoundary';

function show(node: ReactNode): void {
  render(<MantineProvider>{node}</MantineProvider>);
}

/** A server refusal in the form in which the client sees it. */
function refusal(): EcrApiError {
  return new EcrApiError({
    title: 'Період закрито',
    detail: 'Період закрито: зміни потребують окремого погодження.',
    status: 409,
    // ⚠ The placeholder is deliberately NOT from the catalog: the test checks that the component
    // SHOWS the code, not that the code is correct. `ECR-PER-0409` stood here —
    // made up, the `PER` family does not exist; the `ClientErrorCodeTests` guard no longer
    // lets such through. `HTTP-409` is the form `client.ts` generates itself.
    errorCode: 'HTTP-409',
    correlationId: 'cid-test-1',
  });
}

/**
 * A permission refusal in the form in which the client sees it (`ECR-AUTH-0403`).
 *
 * ✎ 2026-09-20. `messageKey` added, and this is not fixture cosmetics. Since the
 * human decision «remove Ukrainian — it must depend on the selected language» took effect,
 * the detail is shown ONLY with this flag: the server sets it when
 * `detail` is assembled from the catalog in the user's language. Without it this test would check
 * a screen on which the detail is deliberately absent — and would not notice the difference.
 *
 * ⚠ «No access to the document» is among the main paths the server already
 * marks, so the fixture describes reality, not the desired state.
 */
function forbidden(): EcrApiError {
  return new EcrApiError({
    title: '⟦err.ECR-AUTH-0403⟧',
    detail: 'You do not have permission for this action.',
    status: 403,
    errorCode: 'ECR-AUTH-0403',
    correlationId: 'cid-test-403',
    extensions2: { messageKey: 'err.ECR-AUTH-0403.forbidden' },
  });
}

interface Page {
  items: string[];
}

function boundary(props: {
  isPending: boolean;
  error: unknown;
  data: Page | undefined;
  onRetry?: () => void;
}): JSX.Element {
  return (
    <AsyncBoundary<Page>
      isPending={props.isPending}
      error={props.error}
      data={props.data}
      isEmpty={(d) => d.items.length === 0}
      emptyTitle="У цьому проєкті ще немає документів"
      emptyHint="Документи з'являються після відкриття періоду."
      skeleton="table"
      {...(props.onRetry === undefined ? {} : { onRetry: props.onRetry })}
    >
      {(d) => <ul>{d.items.map((i) => <li key={i}>{i}</li>)}</ul>}
    </AsyncBoundary>
  );
}

describe('Чотири стани подання', () => {
  it('ФВ-14.25: очікування показує скелет, а не порожній екран', () => {
    show(boundary({ isPending: true, error: null, data: undefined }));

    expect(screen.getByRole('status', { busy: true })).toBeDefined();
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('ФВ-14.22: помилка НІКОЛИ не рендериться як порожній стан (A7-04)', () => {
    show(boundary({ isPending: false, error: refusal(), data: undefined }));

    const alert = screen.getByRole('alert');

    // Server text, not its own «something went wrong».
    expect(alert.textContent).toContain('Період закрито');

    // The stable code and correlation are what is taken to support.
    expect(alert.textContent).toContain('HTTP-409');
    expect(alert.textContent).toContain('cid-test-1');

    // ⛔ The section's main assertion: the empty state is not shown.
    expect(screen.queryByText('У цьому проєкті ще немає документів')).toBeNull();
  });

  it('a refusal replaces the data read before', () => {
    // ✎ F322: this used to hold for every error. A failure that may pass (5xx, no connection) now keeps the content and says since when it
    // is: `AsyncBoundary.notReadAgain.test.tsx`. A refusal is an answer about this person or this thing, so the former data must go.
    show(boundary({ isPending: false, error: refusal(), data: { items: ['Аркуш 1'] } }));

    expect(screen.getByRole('alert')).toBeDefined();
    expect(screen.queryByText('Аркуш 1')).toBeNull();
  });

  it('ФВ-14.23: порожній стан пояснює і пропонує дію', () => {
    show(boundary({ isPending: false, error: null, data: { items: [] } }));

    expect(screen.getByText('У цьому проєкті ще немає документів')).toBeDefined();
    expect(screen.getByText("Документи з'являються після відкриття періоду.")).toBeDefined();
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('дія порожнього стану відсутня, коли права немає', () => {
    show(
      <MantineProvider>
        <AsyncBoundary<Page>
          isPending={false}
          error={null}
          data={{ items: [] }}
          isEmpty={(d) => d.items.length === 0}
          emptyTitle="Немає документів"
        >
          {() => <div />}
        </AsyncBoundary>
      </MantineProvider>,
    );

    // ⚠ The create button is shown by the CALLER and only when the permission exists: the wrapper
    // has no notion of access of its own and cannot invent one.
    expect(screen.queryByRole('button')).toBeNull();
  });

  it('ФВ-14.21: дані показуються, коли вони є', () => {
    show(boundary({ isPending: false, error: null, data: { items: ['Аркуш 1', 'Аркуш 2'] } }));

    expect(screen.getAllByRole('listitem')).toHaveLength(2);
  });

  it('стан помилки веде до виходу: «повторити» викликає запит наново', () => {
    const retry = vi.fn();
    show(boundary({ isPending: false, error: refusal(), data: undefined, onRetry: retry }));

    screen.getByRole('button').click();

    expect(retry).toHaveBeenCalledOnce();
  });
});

/**
 * The fifth state (directive B3, `PR nav-arch #6`, `Q-282`): `no-permission` —
 * `403` is recognised SEPARATELY from other errors and looks neither like empty,
 * nor like an ordinary server refusal (`FR-14.22`, extended by the directive).
 */
describe('П\'ятий стан: no-permission (директива B3)', () => {
  it('403 показує текст сервера і код, БЕЗ кнопки «повторити» — навіть коли onRetry передано', () => {
    const retry = vi.fn();
    show(boundary({ isPending: false, error: forbidden(), data: undefined, onRetry: retry }));

    const alert = screen.getByRole('alert');
    expect(alert.textContent).toContain('⟦err.ECR-AUTH-0403⟧');
    expect(alert.textContent).toContain('You do not have permission for this action.');
    expect(alert.textContent).toContain('ECR-AUTH-0403');
    expect(alert.textContent).toContain('cid-test-403');

    // ⛔ Mutation proof: if `no-permission` silently reused
    // `ErrorAlert` (the same path as for 500/network failure), the «retry»
    // button would appear here, because `onRetry` WAS PASSED. A permission does not appear
    // from a repeated request — there is no button, despite the callback being present.
    expect(screen.queryByRole('button')).toBeNull();
    expect(retry).not.toHaveBeenCalled();
  });

  it('403 НЕ виглядає як порожній стан: заголовок порожнечі відсутній, заголовок відмови — присутній', () => {
    show(boundary({ isPending: false, error: forbidden(), data: undefined }));

    // ⛔ The section's main assertion, the same class as `FR-14.22` for
    // error/empty: if `no-permission` were silently treated as `isEmpty`,
    // the empty-state heading of this test would stand here.
    expect(screen.queryByText('У цьому проєкті ще немає документів')).toBeNull();
    expect(screen.getByText('⟦err.ECR-AUTH-0403⟧')).toBeDefined();
  });

  it('403 без структурованого тіла («HTTP 403») підміняється каталожним заголовком гарда маршруту', () => {
    const raw = new EcrApiError({
      title: 'HTTP 403',
      status: 403,
      errorCode: 'HTTP-403',
      correlationId: 'cid-test-403-raw',
    });

    show(boundary({ isPending: false, error: raw, data: undefined }));

    // ⛔ «HTTP 403» is not an «understandable message» (directive B3): replaced
    // by the same key that `AccessDeniedPage.tsx` (`Q-279`) already shows for
    // a ROUTE refusal — the same text for the same class of refusal.
    expect(screen.queryByText('HTTP 403')).toBeNull();
    expect(screen.getByText('⟦err.ECR-AUTH-0403⟧')).toBeDefined();
  });

  it('403 не перекривається `isEmpty`: дані відсутні (undefined), як і для порожнього стану, але рендер інший', () => {
    // ⚠ Both `no-permission` and `empty` (no data) pass through the same branch
    // `data === undefined` of the MODEL, if the error check did not go first —
    // this test proves that the order of checks (`error` before `isEmpty`/`data`) is not
    // broken: 403 never reaches `EmptyState`.
    show(boundary({ isPending: false, error: forbidden(), data: undefined }));

    expect(screen.getByRole('alert')).toBeDefined();
  });

  it('500 (не 403) і далі показує звичайний ErrorAlert із кнопкою «повторити» — регресія не введена', () => {
    const retry = vi.fn();
    show(boundary({ isPending: false, error: refusal(), data: undefined, onRetry: retry }));

    expect(screen.queryByText('⟦err.ECR-AUTH-0403⟧')).toBeNull();
    screen.getByRole('button').click();
    expect(retry).toHaveBeenCalledOnce();
  });
});
