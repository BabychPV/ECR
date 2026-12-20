import { describe, it, expect } from 'vitest';
import { createUserBody } from '@/features/security/createUserBody';

/**
 * Request body for creating a user.
 *
 * ⛔ Three defects lived exactly here, and all three are silent. What is verified is the **composition
 * of the body** — what the server will see — not "the form opened".
 */
describe('Тіло запиту на створення користувача', () => {
  const local = {
    userName: '  ivanov  ',
    displayName: 'Іванов',
    provider: 'Local',
    sid: '',

    // Placeholder value: the test checks that the field REACHES the server, not
    // some particular password.
    oneTimePassword: 'one-time-placeholder',
    email: ' ivanov@example.com ',
    roleCodes: ['DataEntry'],
  };

  it('A7-60: разовий пароль локального запису йде в запиті', () => {
    // ⛔ Before the fix there was a hard `null` here, while the handler requires a password
    // for a local account: choosing "Local" + "Save" ALWAYS gave 422.
    expect(createUserBody(local).initialPassword).toBe('one-time-placeholder');
  });

  it('A7-60: доменний запис пароля не несе', () => {
    // ⚠ The password of a domain user lives in the catalogue; a second copy of it here
    // would be both superfluous and dangerous.
    const domain = { ...local, provider: 'Windows', sid: 'S-1-5-21-1' };

    expect(createUserBody(domain).initialPassword).toBeNull();
    expect(createUserBody(domain).sid).toBe('S-1-5-21-1');
  });

  it('A7-61: ролі йдуть у запиті', () => {
    // ⛔ `null` here meant "create without any right", and there was nothing to assign a role
    // afterwards.
    expect(createUserBody(local).roleCodes).toEqual(['DataEntry']);
  });

  it('A7-62: адреса йде в запиті й обрізається від пробілів', () => {
    // ⛔ Without an address `NotificationJob` has nobody to send to.
    expect(createUserBody(local).email).toBe('ivanov@example.com');
  });

  it('порожні поля стають null, а не порожніми рядками', () => {
    // ⚠ An empty string and "not set" are different states. The first would pass
    // the "email present" check and give a recipient to whom nothing is sent.
    const bare = { ...local, email: '   ', roleCodes: [], displayName: '  ' };
    const body = createUserBody(bare);

    expect(body.email).toBeNull();
    expect(body.roleCodes).toBeNull();
    expect(body.displayName).toBeNull();
    expect(body.userName).toBe('ivanov');
  });
});
