import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { fireEvent, screen, waitFor } from '@testing-library/react';
import { CreateUserModal } from '@/features/security/CreateUserModal';
import { renderKeepMounted } from '@/test/closedDialogProbe';

/**
 * C-03 (тестер 06.12): «правило 12 символів лише тостом» і AC-2 картки `integ-fx-ui-dialogs-fields` — відмова сервера
 * про введене стоїть ПІД полем, а не тостом поверх підпису.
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
    // Опис поля (під рамкою) несе правило пароля ще до Save.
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

    // Текст відмови — у підписі помилки ПОЛЯ пароля (обгортка цього поля), а не в тості.
    const error = await screen.findByText('Too common.');
    expect(error.closest('.mantine-InputWrapper-root')?.contains(password)).toBe(true);
  });

  it('відмова без відомого поля — рядок над формою, а не під «Login» (огляд b3716df70)', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => problem(409, { errorCode: 'ECR-USR-4090', detail: 'Try again later.', messageKey: 'err.ECR-USR-4090.busy' })));
    renderKeepMounted(<Host />);

    const login = screen.getByLabelText('⟦security.login⟧');
    fireEvent.change(login, { target: { value: 'ivanenko' } });
    fireEvent.click(screen.getByRole('button', { name: '⟦common.save⟧' }));

    await waitFor(() => expect(screen.getByTestId('form-error').textContent).toContain('Try again later.'));
    expect(login.getAttribute('aria-invalid')).not.toBe('true');
  });
});
