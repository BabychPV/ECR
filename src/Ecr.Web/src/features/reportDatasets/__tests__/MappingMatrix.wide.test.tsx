import type { JSX } from 'react';
import { afterEach, describe, expect, it } from 'vitest';
import { cleanup, render, screen } from '@testing-library/react';
import { TestProviders } from '@/test/render';
import { specFromTable, type DatasetSourceSchema } from '../draftModel';
import { diagnosticText } from '../diagnosticText';
import { MappingMatrix } from '../MappingMatrix';

/**
 * integ-rds-max-columns (AC-2, AC-3): джерело на 532 колонки (T3_00 стенда) — матриця відмальовується без падіння за
 * розумний час, а текст зауваження про межу бере число з відповіді сервера, а не з клієнта.
 */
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
  it('матриця на 532 колонки відмальовується з усіма колонками й не повільніше за поріг', () => {
    const started = performance.now();
    render(<Wide />);
    const took = performance.now() - started;

    expect(screen.getAllByText(/^C\d{3}$/).length).toBeGreaterThanOrEqual(WIDE);
    expect(took).toBeLessThan(15_000);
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
