import { createContext } from 'react';

/**
 * Key of the explanation line of the CURRENT route (UI-11, `handle.descriptionKey`).
 *
 * ⚠ Context, not a prop: the explanation belongs to the screen, not to the page markup,
 * so it is set by the route registry (`app/routes.ts`), and `RouteGuard` puts it
 * around the sheet. Otherwise each of the 15 pages would pass `description` itself,
 * and a new page without it would silently stay without an explanation.
 *
 * ⛔ Outside a route (tests, nested cards) the value is `undefined`, and
 * `PageHeader` renders exactly what it rendered before UI-11.
 */
export const PageDescriptionContext = createContext<string | undefined>(undefined);
