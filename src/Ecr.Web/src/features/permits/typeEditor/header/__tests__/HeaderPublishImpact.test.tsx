import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, screen, within } from '@testing-library/react';
import { renderWithMantine } from '@/test/render';
import { HeaderPublishImpact } from '../HeaderPublishImpact';
import { withRole } from '../headerRoles';
import { fakeT, nineFields, Published, Roles } from './headerFixtures';

vi.mock('@/shared/i18n', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@/shared/i18n')>()),
  t: (key: string, params?: Record<string, string | number>) => fakeT(key, params),
}));

afterEach(cleanup);

describe('HeaderPublishImpact', () => {
  it('renders nothing when no role moved and nothing is missing', () => {
    renderWithMantine(<HeaderPublishImpact columns={nineFields()} roles={Roles} published={Published} permitCount={42} />);
    expect(screen.queryByTestId('header-publish-impact')).toBeNull();
  });

  it('lists what changes for a moved role, with the number of permits', () => {
    renderWithMantine(<HeaderPublishImpact columns={withRole(nineFields(), 'r.beta', 'Extended')} roles={Roles} published={Published} permitCount={42} />);
    const box = screen.getByTestId('header-publish-impact');
    expect(within(box).getByText('Role “Actual end date” moves from “Closed on” to “Extended until”.')).toBeTruthy();
    expect(within(box).getByText('After publishing, the validity periods of all 42 permits come from the new field.')).toBeTruthy();
    expect(within(box).queryByRole('alert')).toBeNull();
  });

  it('names what stops publishing: an empty required role and a role on a field of another type', () => {
    const columns = withRole(nineFields(), 'r.alpha', null).map((c) => (c.code === 'Place' ? { ...c, dataType: 'Int' } : c));
    renderWithMantine(<HeaderPublishImpact columns={columns} roles={Roles} published={Published} permitCount={42} />);
    const alert = screen.getByRole('alert');
    expect(within(alert).getByText('This version can’t be published')).toBeTruthy();
    expect(within(alert).getByText('No field has the role “Permit number”. It is required.')).toBeTruthy();
    expect(within(alert).getByText('The role “Location” needs a field of type “Text”.')).toBeTruthy();
    expect(within(alert).getByText('All values are kept.')).toBeTruthy();
  });
});
