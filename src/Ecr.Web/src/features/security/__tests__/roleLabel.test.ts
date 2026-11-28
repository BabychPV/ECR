import { describe, expect, it } from 'vitest';
import type { RoleView } from '@/api/types';
import { humanizeRoleCode, roleLabel } from '@/features/security/roleLabel';

/**
 * Назва ролі з `GET /roles` (`nameL10n`) замість коду.
 *
 * ⚠ МУТАЦІЯ: повернути `role?.code` (як до фіксу) — червоніє перший випадок.
 */

const base: RoleView = {
  id: 3,
  code: 'FlareOps',
  isActive: true,
  isBuiltIn: false,
  permissions: [],
  dangerousPermissions: [],
};

describe('roleLabel', () => {
  it('бере назву з відповіді', () => {
    expect(roleLabel({ ...base, nameL10n: { values: { en: 'Flare operators' } } })).toBe('Flare operators');
  });

  it('без назви — читабельний вигляд коду (LUX AC-24)', () => {
    expect(roleLabel(base)).toBe('Flare ops');
    expect(roleLabel({ ...base, nameL10n: null })).toBe('Flare ops');
    expect(roleLabel({ ...base, nameL10n: { values: { en: '' } } })).toBe('Flare ops');
  });

  it('назва, що повторює код (так сід кладе роль без перекладу), — теж читабельний код', () => {
    expect(roleLabel({ ...base, code: 'LandApprover', nameL10n: { values: { en: 'LandApprover' } } })).toBe('Land approver');
    expect(roleLabel({ ...base, code: 'BootstrapAdministrator', nameL10n: { values: { en: 'BootstrapAdministrator' } } })).toBe(
      'Bootstrap administrator',
    );
  });

  it('humanizeRoleCode: регістр, абревіатури, роздільники', () => {
    expect(humanizeRoleCode('DataEntry')).toBe('Data entry');
    expect(humanizeRoleCode('SSRSViewer')).toBe('SSRS viewer');
    expect(humanizeRoleCode('flare_ops-team')).toBe('Flare ops team');
    expect(humanizeRoleCode('Viewer')).toBe('Viewer');
  });

  it('ролі немає — порожньо', () => {
    expect(roleLabel(undefined)).toBe('');
  });
});
