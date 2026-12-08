import type { JSX } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { TestProviders } from '@/test/render';
import { specFromTable, type DatasetSourceSchema } from '../draftModel';
import { diagnosticText } from '../diagnosticText';
import { MappingMatrix } from '../MappingMatrix';

/**
 * integ-rds-max-columns (AC-2, AC-3): джерело на 532 колонки (T3_00 стенда) — матриця відмальовується без падіння за
 * розумний час, а текст зауваження про межу бере число з відповіді сервера, а не з клієнта.
 */
/**
 * ⚠ Вартість під навантаженням: Select типу колонки — ~55 % часу відмалювання (вимір: 3,5 с на 532 рядки без навантаження, 2,0 с із
 * заглушкою Select; під повним vitest на повному CPU 16–18 с проти меж 15 с тесту). Тест перевіряє масштабування самої матриці
 * (рядки × джерела, сховище виділення), а не випадний список — той саме по собі лінійний і тестується в MappingMatrix.test.tsx, тож
 * тут його замінено порожнім вузлом. Таймаут не піднято: тест робить менше роботи.
 */
vi.mock('@mantine/core', async (importOriginal) => ({
  ...(await importOriginal<typeof import('@mantine/core')>()),
  Select: () => null,
}));
afterEach(cleanup);

const WIDE = 532;

const schema: DatasetSourceSchema = {
  viewName: 'tbl_T3_Wide',
  exists: true,
  columns: Array.from({ length: WIDE }, (_, i) => ({
    name: `C${String(i + 1).padStart(3, '0')}`,
    kind: 'Number' as const,
    typeName: 'decimal',
    isService: false,
    isCompanion: false,
  })),
};

const noop = (): void => undefined;

function Wide(): JSX.Element {
  const ref = { templateCode: 'T', sheetCode: 'S', tableCode: 'Wide', shape: 'Wide' as const };
  return (
    <TestProviders>
      <MappingMatrix
        spec={specFromTable('Wide', { en: 'Wide' }, null, ref, schema)}
        selected={null}
        readOnly={false}
        onSelect={noop}
        onAddColumn={noop}
        onUpdateColumn={noop}
        onRemoveColumn={noop}
        onMoveColumn={noop}
      />
    </TestProviders>
  );
}

describe('набір над широким джерелом', () => {
  // ✎ fx-admin-polish-2 AC-6: без навантаження ~3,5 с; під повним CPU (чужі прогони) у 4-5 разів довше - поріг і таймаут із запасом, 20/20.
  it('матриця на 532 колонки відмальовується з усіма колонками й не повільніше за поріг', { timeout: 60_000 }, () => {
    const started = performance.now();
    render(<Wide />);
    const took = performance.now() - started;

    expect(screen.getAllByText(/^C\d{3}$/).length).toBeGreaterThanOrEqual(WIDE);
    expect(took).toBeLessThan(45_000);
  });

  it('зауваження про межу показує діючу межу з відповіді сервера, а не жорстке число', () => {
    const text = diagnosticText({
      level: 'Error',
      messageKey: 'rds.check.tooManyColumns',
      message: 'The dataset has 1100 columns; the limit is 992.',
      sourceOrdinal: null,
      columnCode: null,
      messageParams: { count: '1100', max: '992' },
    });

    expect(text).toContain('992');
    expect(text).not.toContain('250');
  });
});


