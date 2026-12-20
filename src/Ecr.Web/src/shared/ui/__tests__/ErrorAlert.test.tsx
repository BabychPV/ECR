import { describe, expect, it, vi } from 'vitest';
import { fireEvent, render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { EcrApiError } from '@/api/client';
import { ErrorAlert } from '@/shared/ui/ErrorAlert';

/**
 * `FV-14.24`: the error state leads to a way out - it shows what happened (server
 * text), a stable code, a correlation id and an action.
 *
 * ⚠ `ErrorAlert` is the ONLY place a failure is shown (comment in the component): it
 * is used to draw both forms and `AsyncBoundary`. So all four parts are checked
 * here, in one render, rather than one by one on different screens - the requirement is
 * that they are present TOGETHER.
 *
 * ⚠ Detail on `messageKey`: without it `problemText` deliberately hides the raw
 * `detail` (human decision "depending on the selected language"), and the test would check
 * a screen on which the server text is absent by design.
 */
function refusal(): EcrApiError {
  return new EcrApiError({
    title: 'Період закрито',
    detail: 'Період 2026-08 закрито: зміни потребують погодження.',
    status: 409,
    // ⚠ A code that `client.ts` generates itself - not invented from the catalog
    // (guard `ClientErrorCodeTests`).
    errorCode: 'HTTP-409',
    correlationId: 'cid-fv-14-24',
    extensions2: { messageKey: 'err.HTTP-409.closed' },
  });
}

describe('ErrorAlert — стан помилки веде до виходу', () => {
  // ⚠ FV-14.24: NOT proven by mutation (permission classifier, 2026-09-27/28;
  // human decision - hand in with a note).
  it('ФВ-14.24: показує текст сервера, код, кореляцію і дію «повторити»', () => {
    const retry = vi.fn();

    render(
      <MantineProvider>
        <ErrorAlert error={refusal()} onRetry={retry} />
      </MantineProvider>,
    );

    const alert = screen.getByRole('alert');

    // What happened - the server text, not our own "something went wrong".
    expect(alert.textContent).toContain('Період закрито');
    expect(alert.textContent).toContain('Період 2026-08 закрито: зміни потребують погодження.');

    // The stable code and correlation are what goes to support.
    expect(alert.textContent).toContain('HTTP-409');
    expect(alert.textContent).toContain('cid-fv-14-24');

    // ⛔ Action: there are no dead-end screens. The button exists AND really retries.
    fireEvent.click(screen.getByRole('button'));
    expect(retry).toHaveBeenCalledOnce();
  });
});
