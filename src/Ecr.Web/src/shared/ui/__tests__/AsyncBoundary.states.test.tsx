import { describe, it, expect, vi, afterEach, beforeEach, beforeAll } from 'vitest';
import { render, screen, cleanup, act } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import type { ReactNode } from 'react';
import { EcrApiError } from '@/api/client';
import { AsyncBoundary, EmptyState, ErrorState, ForbiddenState } from '@/shared/ui/AsyncBoundary';

/**
 * Three view states, extracted from `AsyncBoundary` as separate components
 * (directive #15, §2, Layer 2; rule `L10`: «no permissions» ≠ «empty» ≠
 * «filter found nothing»).
 *
 * ⛔ The existing `AsyncBoundary.test.tsx` is not changed by a single line — and this is the main
 * acceptance criterion of this change. The last `describe` here proves why it
 * did NOT have to change: the error path inside the wrapper draws exactly the same thing
 * as it drew before.
 */
function show(node: ReactNode): void {
  render(<MantineProvider>{node}</MantineProvider>);
}

function refusal(correlationId = 'cid-state-1'): EcrApiError {
  return new EcrApiError({
    title: 'Період закрито',
    detail: 'Період закрито: зміни потребують окремого погодження.',
    status: 409,
    errorCode: 'HTTP-409',
    correlationId,
  });
}

function forbidden(): EcrApiError {
  return new EcrApiError({
    title: 'Немає права на цей ресурс',
    detail: 'You do not have permission for this action.',
    status: 403,
    errorCode: 'ECR-AUTH-0403',
    correlationId: 'cid-state-403',
  });
}

/**
 * ⚠ `navigator.clipboard` does NOT exist in jsdom at all. Mantine survives this
 * (`useClipboard` sets itself an error and stays silent), so without a stub the copy test
 * would be FALSE-GREEN: the button is in place, it gets pressed, but
 * nobody sees the copied value. What must be checked is exactly the VALUE —
 * otherwise the proof boils down to «the button exists».
 */
let written: string[] = [];

beforeEach(() => {
  written = [];

  Object.defineProperty(navigator, 'clipboard', {
    configurable: true,
    value: {
      writeText: (value: string) => {
        written.push(value);

        return Promise.resolve();
      },
    },
  });
});

/**
 * ⛔ Warm-up of `React.lazy`, and without it half of the checks below would be
 * FALSE-GREEN.
 *
 * The copy button loads behind `import()` (budget `D-132`, see the comment
 * in `AsyncBoundary.tsx`), i.e. in the first frame it is NEVER there — neither when
 * `copyLabel` is not passed, nor when it is. Then «there is no copy button» and
 * «exactly one button» are always green, i.e. they check nothing.
 *
 * After the first resolved `import()` React remembers the module, and subsequent
 * renders draw the button SYNCHRONOUSLY — the «is there» and «is not there» assertions can again be
 * made in the same frame.
 *
 * ⚠ The module is first imported directly, and only then rendered. Otherwise
 * a cold `import()` ran inside the 1 s of `findByRole`: the file starts in the first
 * second of a full run, when all workers pull modules together, and
 * on 2026-09-21 under load the warm-up failed exactly here — «Unable to find
 * role="button" and name "Copy warm-up"», and with it the whole file.
 * The render below stays: it warms up `React.lazy` itself, not the module.
 */
beforeAll(async () => {
  await import('@/shared/ui/CorrelationCopy');

  render(
    <MantineProvider>
      <ErrorState error={refusal('cid-прогрів')} copyLabel="Прогрів копіювання" />
    </MantineProvider>,
  );

  await screen.findByRole('button', { name: 'Прогрів копіювання' });
  cleanup();
});

afterEach(() => {
  cleanup();
});

describe('EmptyState — окремий компонент', () => {
  it('пояснює і пропонує дію; без даних нічого зайвого не малює', () => {
    show(
      <EmptyState
        title="Фільтр нічого не знайшов"
        hint="Спробуйте зняти фільтр за періодом."
        action={<button type="button">Зняти фільтри</button>}
      />,
    );

    expect(screen.getByText('Фільтр нічого не знайшов')).toBeDefined();
    expect(screen.getByText('Спробуйте зняти фільтр за періодом.')).toBeDefined();
    expect(screen.getByRole('button', { name: 'Зняти фільтри' })).toBeDefined();

    // ⛔ `L10`: this is NOT an error. Empty and error must not look
    // the same, and `role="alert"` is exactly what distinguishes them for a screen reader.
    expect(screen.queryByRole('alert')).toBeNull();
  });

  it('без hint і без action лишається сам заголовок', () => {
    show(<EmptyState title="Порожньо" />);

    expect(screen.getByText('Порожньо')).toBeDefined();
    expect(screen.queryByRole('button')).toBeNull();
  });
});

describe('ForbiddenState — окремий компонент', () => {
  it('показує відмову з кодом і кореляцією, але БЕЗ кнопки «повторити»', () => {
    show(<ForbiddenState error={forbidden()} />);

    const alert = screen.getByRole('alert');
    expect(alert.textContent).toContain('Немає права на цей ресурс');
    expect(alert.textContent).toContain('ECR-AUTH-0403');
    expect(alert.textContent).toContain('cid-state-403');

    // A permission does not appear from a repeated request by the same user.
    expect(screen.queryByRole('button')).toBeNull();
  });
});

/**
 * ⛔ `ErrorState` is a wrapper around `ErrorAlert`, not a second edition of it.
 * Both are proven: that a code with correlation shows EXACTLY `ErrorAlert`
 * (the `Alert` markup with `role="alert"`, its own «retry» button), and that
 * `ErrorState` adds exactly one thing — copying.
 */
describe('ErrorState — код, кореляція і Copy через ErrorAlert', () => {
  it('без copyLabel рендерить ДОСЛІВНО ErrorAlert: одна кнопка, і та — «повторити»', () => {
    const retry = vi.fn();
    show(<ErrorState error={refusal()} onRetry={retry} />);

    const alert = screen.getByRole('alert');
    expect(alert.textContent).toContain('Період закрито');
    expect(alert.textContent).toContain('HTTP-409');
    expect(alert.textContent).toContain('cid-state-1');

    // ⛔ Mutation proof in the direction «made copying always on»: then there would be
    // TWO buttons here, and the nameless copy button would also fail `button-name`
    // in the a11y gate.
    expect(screen.getAllByRole('button')).toHaveLength(1);

    screen.getByRole('button').click();
    expect(retry).toHaveBeenCalledOnce();
  });

  it('із copyLabel з’являється кнопка копіювання — і копіює САМЕ correlation id', async () => {
    show(<ErrorState error={refusal('cid-copy-42')} copyLabel="Скопіювати кореляцію" />);

    // Showing the code and correlation stays with `ErrorAlert` — both in the same alert.
    const alert = screen.getByRole('alert');
    expect(alert.textContent).toContain('HTTP-409');
    expect(alert.textContent).toContain('cid-copy-42');

    const copy = screen.getByRole('button', { name: 'Скопіювати кореляцію' });

    await act(async () => {
      copy.click();
    });

    /*
     * ⛔ The most important assertion in the file is the VALUE, not the fact of the press.
     * Mutation proof: in `ErrorState` replace `value={correlationId}` with
     * `value={error.problem.errorCode}` — the button stays in place, the test
     * fails. Remove the button entirely — it fails differently, on the lookup by name.
     */
    expect(written).toEqual(['cid-copy-42']);
  });

  it('кнопка копіювання НЕ підміняє «повторити» — доступні обидві дії', () => {
    const retry = vi.fn();
    show(<ErrorState error={refusal()} onRetry={retry} copyLabel="Скопіювати кореляцію" />);

    expect(screen.getByRole('button', { name: 'Скопіювати кореляцію' })).toBeDefined();

    screen.getByRole('button', { name: '⟦common.retry⟧' }).click();
    expect(retry).toHaveBeenCalledOnce();
  });

  it('помилка без кореляції (не відповідь сервера) кнопки копіювання не отримує', () => {
    // ⚠ A network failure did not reach the server — no correlation exists, and the
    // «copy» button would promise support an identifier that does not exist (`D15-06`).
    show(<ErrorState error={new Error('Failed to fetch')} copyLabel="Скопіювати кореляцію" />);

    expect(screen.queryByRole('button', { name: 'Скопіювати кореляцію' })).toBeNull();
    expect(screen.getByRole('alert')).toBeDefined();
  });

  it('без помилки не рендерить нічого', () => {
    const { container } = render(
      <MantineProvider>
        <ErrorState error={null} copyLabel="Скопіювати кореляцію" />
      </MantineProvider>,
    );

    expect(container.querySelector('[role="alert"]')).toBeNull();
    expect(screen.queryByRole('button')).toBeNull();
  });
});

/**
 * ⛔ Compatibility guard: the wrapper now goes through `ErrorState`/
 * `ForbiddenState`, and here it is proven that this is a refactor, not a change of
 * behaviour.
 */
describe('AsyncBoundary через винесені стани — поведінка та сама', () => {
  it('помилка всередині обгортки лишається однією кнопкою «повторити»', () => {
    const retry = vi.fn();

    show(
      <AsyncBoundary<string[]>
        isPending={false}
        error={refusal()}
        data={undefined}
        onRetry={retry}
      >
        {() => <div />}
      </AsyncBoundary>,
    );

    // ⛔ Exactly ONE button. If the wrapper started asking for copying, the existing
    // `AsyncBoundary.test.tsx` would fail on `getByRole('button')` — «found
    // two», i.e. not for its own reason.
    expect(screen.getAllByRole('button')).toHaveLength(1);

    screen.getByRole('button').click();
    expect(retry).toHaveBeenCalledOnce();
  });

  it('403 усередині обгортки — той самий ForbiddenState', () => {
    show(
      <AsyncBoundary<string[]> isPending={false} error={forbidden()} data={undefined}>
        {() => <div />}
      </AsyncBoundary>,
    );

    expect(screen.getByRole('alert').textContent).toContain('cid-state-403');
    expect(screen.queryByRole('button')).toBeNull();
  });
});
