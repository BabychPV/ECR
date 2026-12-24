import { describe, expect, it } from 'vitest';
import { generatePath } from 'react-router-dom';
import { routes } from '@/app/routes';
import { myTaskDocumentHref } from '@/features/jobs/MyTasksDrawer';
import { staleDocumentHref } from '@/features/jobs/myTasks';

/**
 * The link to a document from the drawer leads to the same place as the route registry.
 *
 * ⛔ `features` do not import `app` (a rule recorded in `JobFacts.tsx`), so
 * the address in the drawer is a literal. A literal checked by nobody against the registry is
 * exactly the defect that already happened in `AppLayout` before `navRoutes`: the same path
 * was typed as a string in TWO places and nothing stopped them from diverging.
 *
 * ⚠ So the comparison lives in a TEST — a place that may import `app`; the same
 * technique that `features/search/__tests__/searchRoute.test.ts` already uses.
 *
 * Mutation: change `/documents/` to `/document/` in `MyTasksDrawer.tsx` — the test
 * goes red.
 */
describe('адреса документа в шухляді «My tasks»', () => {
  it('збігається з routes.documentDetail', () => {
    expect(myTaskDocumentHref(42)).toBe(
      generatePath(routes.documentDetail.path, { id: '42' }),
    );
  });
});

describe('адреса документа за період у блоці «Потребують перерахунку»', () => {
  it('веде на маршрут документа і несе periodKey (інакше банер «Перерахувати» не видно)', () => {
    const href = staleDocumentHref(42, 202610);

    expect(href).toBe(`${generatePath(routes.documentDetail.path, { id: '42' })}?periodKey=202610&focusMonth=10`);
  });
});
