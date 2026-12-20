import { useEffect, useState } from 'react';
import { apiFetch, EcrApiError } from '@/api/client';
import { withBusyRetry } from '@/api/busyRetry';
import type { components } from '@/api/schema';

/**
 * Public data of the sign-in screen (`BE-07`, `GET /api/v1/public/bootstrap`).
 *
 * ⚠ The type is taken from the GENERATED schema, not written by hand. Handwritten
 * response types are what produced `A7-34`/`A7-35`/`A7-36`: a field named differently than on the
 * server breaks nothing — it is simply `undefined`, while the compiler promised a
 * string.
 */
export type PublicBootstrap = components['schemas']['PublicBootstrapResponse'];

/**
 * What to show until (or if) the server has not responded.
 *
 * ⛔ Both sign-in methods are ENABLED, not disabled. This is not optimism: the only
 * consequence of an error in this direction is a button that gives a 401 with an explanation; the consequence of the
 * opposite is a sign-in form WITHOUT ANY way to sign in because of a network failure on an
 * auxiliary request. The second has no way to fix itself from the user's side.
 *
 * ⚠ The version is empty, and so the footer with it is simply not drawn — inventing
 * "1.0.0" here would mean showing a number nobody asked for.
 */
const SIGN_IN_FALLBACK: PublicBootstrap = {
  productVersion: '',
  languages: [],
  windowsSignInEnabled: true,
  localSignInEnabled: true,
};

/**
 * One anonymous request; called before any authentication.
 *
 * ⚠ PSS-29: "busy" (`429` with `Retry-After`) retries by itself — otherwise the sign-in screen would silently stay on
 * fallback values (without the language switcher and the version) until the next reload.
 */
function fetchPublicBootstrap(shouldContinue: () => boolean): Promise<PublicBootstrap> {
  return withBusyRetry(() => apiFetch<PublicBootstrap>('/api/v1/public/bootstrap'), { shouldContinue });
}

/**
 * Public data for the sign-in screen.
 *
 * ⛔ `useState`/`useEffect`, NOT `useQuery`, and this is not a style choice.
 * `LoginPage` is the only screen that is also rendered outside `QueryClientProvider`
 * (component tests mount it under just `MantineProvider` +
 * `MemoryRouter`), while `useQuery` without a provider throws on render. A React Query
 * hook would turn an auxiliary request into a condition for the sign-in form to work —
 * exactly the opposite of what it must achieve.
 *
 * ⚠ A failure is NOT returned to the caller and is shown nowhere: this is auxiliary
 * data, not screen content. A red "failed to load bootstrap" band
 * above a working sign-in form would scare with no action to take.
 */
export function usePublicBootstrap(onPasswordChangeRequired?: () => void): PublicBootstrap {
  const [value, setValue] = useState<PublicBootstrap>(SIGN_IN_FALLBACK);

  useEffect(() => {
    let live = true;

    fetchPublicBootstrap(() => live)
      .then((data) => {
        // ⚠ Form check, not trust in the type: `apiFetch` is typed
        // by a generic, i.e. it checks NOTHING at runtime. A response of another
        // shape (a proxy, a carrier's sign-in page, a `fetch` replaced in a test)
        // would otherwise give `languages.map` on `undefined` and a white screen
        // instead of the sign-in form.
        if (!live || data === null || typeof data !== 'object') return;

        setValue({
          productVersion: typeof data.productVersion === 'string' ? data.productVersion : '',
          languages: Array.isArray(data.languages) ? data.languages : [],
          windowsSignInEnabled: data.windowsSignInEnabled !== false,
          localSignInEnabled: data.localSignInEnabled !== false,
        });
      })
      .catch((error: unknown) => {
        // ⛔ A2-06 item 3: `428` — the session is ALIVE, but with a one-time password (`/login`
        // opened in a new tab / F5). The sign-in form is redundant here: the person must
        // change the password. The client cannot remove the request itself (HttpOnly cookie).
        if (live && error instanceof EcrApiError && error.problem.status === 428) onPasswordChangeRequired?.();
        // The rest — silently: see ⚠ above.
      });

    return () => {
      live = false;
    };
  }, []);

  return value;
}
