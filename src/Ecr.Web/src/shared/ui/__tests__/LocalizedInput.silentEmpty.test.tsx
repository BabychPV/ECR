import { describe, it, expect, vi, afterEach } from 'vitest';
import { screen, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { LocalizedInput } from '@/shared/ui/LocalizedInput';
import { renderWithMantine } from '@/test/render';

/**
 * A failed languages registry request made the form UNFILLABLE and said nothing about it.
 *
 * ⛔ There was `(languages.data ?? []).map(…)` here - the same pattern against
 * which `AsyncBoundary` exists: "a failed request turns into „no
 * data“". But the consequence is worse than an empty list. On a failure of
 * `GET /api/v1/languages` the component drew ZERO fields, while the form next to it stayed
 * with a blocked button and the hint "still required: Name"
 * (`CreateProjectModal.tsx`): the application demanded filling a field that does not exist
 * on screen.
 *
 * ⚠ The component is shared - it is in every create form (project, template,
 * reference, unit), so one failure broke them all equally silently.
 */

function respond(reply: () => Response): void {
  vi.stubGlobal('fetch', vi.fn(async () => reply()));
}

function json(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  });
}

function show(): void {
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });

  renderWithMantine(
    <QueryClientProvider client={client}>
      <LocalizedInput label="Назва" value={{}} onChange={() => {}} />
    </QueryClientProvider>,
  );
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('LocalizedInput: відмова реєстру мов не виглядає як «полів немає»', () => {
  it('сервер відмовив — на екрані ВІДМОВА, а не порожнеча', async () => {
    respond(() =>
      json(
        {
          type: 'about:blank',
          title: 'Internal Server Error',
          status: 500,
          detail: 'реєстр мов прочитати не вдалося',
          errorCode: 'ECR-SYS-0500',
          correlationId: 'cid-lang-1',
          messageKey: 'err.ECR-SYS-0500.unexpected',
        },
        500,
      ),
    );

    show();

    /*
     * ⛔ The main assertion, and it was the false one: before the fix there was
     * NOTHING here - no fields, and no hint of a failure.
     */
    const alert = await screen.findByRole('alert');

    expect(alert.textContent ?? '').toContain('ECR-SYS-0500');

    // And the mirror: there really are no fields - but now the person is told why.
    expect(screen.queryAllByRole('textbox')).toHaveLength(0);
  });

  it('реєстр мов ПОРОЖНІЙ — теж сказано, а не мовчки нуль полів', async () => {
    /*
     * ⚠ An empty registry is not the same as a failure: the cause lies in
     * administration (`FV-2.2`), not in the network. But staying silent about it
     * is likewise not allowed - a form without a single name field is unfillable.
     */
    respond(() => json([]));
    show();

    await waitFor(() => {
      expect(document.querySelector('[data-localized-input="empty"]')).not.toBeNull();
    });

    expect(screen.queryAllByRole('textbox')).toHaveLength(0);
  });

  it('мови приїхали — по полю на кожну, як і було', async () => {
    /*
     * ⛔ The mirror, without which the rest is worthless: the fix must not have broken
     * the main path. Two fields, labelled with the language name.
     */
    respond(() =>
      json([
        { code: 'en', nameNative: 'English', isDefault: true },
        { code: 'kz', nameNative: 'Қазақша', isDefault: false },
      ]),
    );

    show();

    await waitFor(() => {
      expect(screen.queryAllByRole('textbox')).toHaveLength(2);
    });

    expect(screen.getByLabelText('Назва · English')).toBeDefined();
    expect(screen.getByLabelText('Назва · Қазақша')).toBeDefined();
    expect(screen.queryByRole('alert')).toBeNull();
  });
});
