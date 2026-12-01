import { describe, expect, it } from 'vitest';
import { render, screen } from '@testing-library/react';
import { createMemoryRouter, matchRoutes, RouterProvider, type RouteObject } from 'react-router-dom';
import { router } from '@/app/router';

/**
 * doc-flow-ui-polish AC-x: `/documents` (без id) не падає в «Page not found» — це адреса, яку набирають і діляться нею.
 * Вона веде на головну (`/`), а там охоронець маршруту показує «Немає доступу» акаунту без прав, а решті — список.
 *
 * ⚠ Маршрут — з РЕАЛЬНОГО `router.routes` (як `methodologyBareRoute.test.tsx`), редирект — у мінімальному memory-роутері.
 */
describe('/documents → /', () => {
  it('гола адреса знаходить власний маршрут, а не пастку "*"', () => {
    const matches = matchRoutes(router.routes, '/documents');
    const leaf = matches?.[matches.length - 1];

    expect(leaf?.route.path).toBe('documents');
  });

  it('редирект замінює адресу на головну', async () => {
    const leaf = matchRoutes(router.routes, '/documents')?.at(-1)?.route;
    expect(leaf?.element).toBeDefined();

    const routes: RouteObject[] = [
      { path: 'documents', element: leaf?.element },
      { path: '/', element: <div data-testid="home-screen">home</div> },
    ];
    const memory = createMemoryRouter(routes, { initialEntries: ['/documents'] });

    render(<RouterProvider router={memory} />);

    expect(await screen.findByTestId('home-screen')).toBeTruthy();
    expect(memory.state.location.pathname).toBe('/');
    expect(memory.state.historyAction).toBe('REPLACE');
  });
});
