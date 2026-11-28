import { describe, expect, it } from 'vitest';
import { t } from '@/shared/i18n';
import { versionLabel } from '../versionLabel';

describe('versionLabel (AC-13)', () => {
  it('чернетка з сентинелом 9999 — слово «Draft», а не «1.1.1.9999»', () => {
    expect(versionLabel({ version: '1.1.1.9999', status: 'Draft' })).toBe(t('status.version.Draft'));
    expect(versionLabel({ version: '9999', status: 'Draft' })).toBe(t('status.version.Draft'));
  });

  it('звичайна чернетка і опублікована версія (навіть із хвостом 9999) лишають номер', () => {
    expect(versionLabel({ version: '1.1.2.0', status: 'Draft' })).toBe('1.1.2.0');
    expect(versionLabel({ version: '1.1.1.9999', status: 'Published' })).toBe('1.1.1.9999');
    expect(versionLabel({ version: '1.1.1.19999', status: 'Draft' })).toBe('1.1.1.19999');
  });
});
