import { describe, expect, it } from 'vitest';
import { render, screen } from '@testing-library/react';
import { MantineProvider } from '@mantine/core';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { RoleScopeFields } from '@/features/security/UserRoleScopes';
import { isAdministratorRole } from '@/features/security/roleScope';
import { testTheme } from '@/test/render';

/**
 * ✎ ux-tester-b48-meds AC-6: у формі доступу роль адміністратора всього (`Document.AdministerAll`) не має поля області -
 * лише підказка; інші ролі лишаються з полем.
 */
describe('RoleScopeFields: administrator role', () => {
  it('isAdministratorRole звіряє право Document.AdministerAll', () => {
    expect(isAdministratorRole({ permissions: ['Document.AdministerAll'] })).toBe(true);
    expect(isAdministratorRole({ permissions: ['Document.View'] })).toBe(false);
    expect(isAdministratorRole(undefined)).toBe(false);
  });

  it('роль-адміністратор - підказка замість поля області, звичайна роль - поле', () => {
    render(
      <MantineProvider theme={testTheme}>
        <QueryClientProvider client={new QueryClient({ defaultOptions: { queries: { retry: false } } })}>
          <RoleScopeFields
            selected={['SystemAdministrator', 'DataEntry']}
            draft={{}}
            state="ready"
            error={null}
            onChange={() => undefined}
            administratorRole={(code) => code === 'SystemAdministrator'}
            roleName={(code) => (code === 'SystemAdministrator' ? 'System administrator' : 'Data entry')}
          />
        </QueryClientProvider>
      </MantineProvider>,
    );

    expect(screen.getByTestId('scope-admin-role').textContent).toContain('System administrator');
    expect(screen.getByTestId('scope-admin-role').textContent).not.toContain('SystemAdministrator');
    expect(screen.getByLabelText(/security\.scopeProjects.* · Data entry/)).toBeTruthy();
    expect(screen.getAllByTestId('scope-fields')).toHaveLength(1);
  });
});
