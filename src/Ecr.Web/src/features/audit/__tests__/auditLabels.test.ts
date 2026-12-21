import { describe, expect, it } from 'vitest';
import { entityTypeLabel, humanizeIdentifier, operationLabel, securityEventLabel } from '../auditLabels';

/**
 * RC19: the operation, entity and security event in the Audit journal — not raw identifiers.
 *
 * ⛔ The catalog is not loaded in client tests, so `t()` gives a marked key
 * `⟦key⟧` only for keys that ARE in the catalog; for absent ones `hasText` is false — and the label must be
 * a readable form of the identifier, not a raw server string.
 */
describe('humanizeIdentifier', () => {
  it('розбиває PascalCase на слова, лишаючи перше з великої', () => {
    expect(humanizeIdentifier('SaveCollectionSchedule')).toBe('Save collection schedule');
  });

  it('прибирає схему БД і крапки', () => {
    expect(humanizeIdentifier('cfg.TableDef')).toBe('Table def');
    expect(humanizeIdentifier('Project.CurrentPeriod')).toBe('Project current period');
  });

  it('порожній результат — повертає вхід', () => {
    expect(humanizeIdentifier('')).toBe('');
  });
});

describe('підписи журналу Audit: невідоме значення', () => {
  it('операція, якої немає в каталозі, — читабельна, а не сира', () => {
    expect(operationLabel('CreateSourceEventMap')).toBe('Create source event map');
  });

  it('сутність без ключа — без схеми й у словах', () => {
    expect(entityTypeLabel('cfg.SomethingNew')).toBe('Something new');
  });

  it('подія безпеки без ключа — у словах', () => {
    expect(securityEventLabel('JobRestarted')).toBe('Job restarted');
  });
});
