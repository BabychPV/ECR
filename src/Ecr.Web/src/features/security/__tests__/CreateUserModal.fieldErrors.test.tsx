import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { CreateUserModal } from '@/features/security/CreateUserModal';
import { renderKeepMounted } from '@/test/closedDialogProbe';

/**
 * C-03 (tester 06.12): "the 12-character rule only as a toast" and AC-2 of the card `integ-fx-ui-dialogs-fields` — the server's refusal
 * about the entered value stands UNDER the field, not as a toast over the label.
 */

function Host(): JSX.Element {
  return <CreateUserModal opened onClose={() => undefined} roles={[]} rolesError={null} onRetry={() => undefined} />;
}

function problem(status: number, body: Record<string, unknown>): Response {
  return new Response(JSON.stringify({ title: 'Refused', status, correlationId: 'c-1', ...body }), {
    status,
    headers: { 'content-type': 'application/problem+json' },
  });
}

async function chooseLocal(): Promise<void> {
  fireEvent.click(screen.getByRole('textbox', { name: /security\.kind/ }));
  fireEvent.click(await screen.findByRole('option', { name: 'Local', hidden: true }));
}

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('New user: пароль і відмови сервера біля поля', () => {
  it('правило пароля видно до Save; короткий пароль тримає Save вимкненим із поясненням', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => problem(500, { errorCode: 'ECR-SYS-0500' })));
    renderKeepMounted(<Host />);

    fireEvent.change(screen.getByLabelText('⟦security.login⟧'), { target: { value: 'ivanenko' } });
    await chooseLocal();
    const password = await screen.findByLabelText(/security\.oneTimePassword/, { selector: 'input' });
    // The field description (under the border) carries the password rule even before Save.
    const policy = screen.getAllByText(/⟦password\.policy⟧/);
    expect(policy.some((node) => node.closest('.mantine-InputWrapper-root')?.contains(password) === true)).toBe(true);

    fireEvent.change(password, { target: { value: 'short' } });
    const save = screen.getByRole('button', { name: '⟦common.save⟧' });
    expect(save).toHaveProperty('disabled', true);
    expect(save.closest('[data-disabled-reason]')).not.toBeNull();

    fireEvent.change(password, { target: { value: 'Long-Enough-2026' } });
    await waitFor(() => expect(save).toHaveProperty('disabled', false));
  });

  it('422 сервера про пароль — підпис під полем пароля (aria-invalid), а не тост', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(async () => problem(422, { errorCode: 'ECR-PWD-0422', detail: 'Too common.', messageKey: 'err.ECR-PWD-0422.common' })),
    );
    renderKeepMounted(<Host />);

    fireEvent.change(screen.getByLabelText('⟦security.login⟧'), { target: { value: 'ivanenko' } });
    await chooseLocal();
    const password = await screen.findByLabelText(/security\.oneTimePassword/, { selector: 'input' });
    fireEvent.change(password, { target: { value: 'Password12345' } });
    fireEvent.click(screen.getByRole('button', { name: '⟦common.save⟧' }));

    // The refusal text is in the error label of the password FIELD (the wrapper of that field), not in a toast.
    const error = await screen.findByText('Too common.');
    expect(error.closest('.mantine-InputWrapper-root')?.contains(password)).toBe(true);
  });

  it('відмова без відомого поля — рядок над формою, а не під «Login» (огляд b3716df70)', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => problem(422, { errorCode: 'ECR-REQ-0422', detail: 'Try again later.', messageKey: 'err.ECR-REQ-0422' })));
    renderKeepMounted(<Host />);

    const login = screen.getByLabelText('⟦security.login⟧');
    fireEvent.change(login, { target: { value: 'ivanenko' } });
    fireEvent.click(screen.getByRole('button', { name: '⟦common.save⟧' }));

    await waitFor(() => expect(screen.getByTestId('form-error').textContent).toContain('Try again later.'));
    expect(login.getAttribute('aria-invalid')).not.toBe('true');
  });
});
