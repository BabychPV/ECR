import { readFileSync } from 'node:fs';
import path from 'node:path';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { showWarning } from '@/shared/ui/notify';
import { lazyPiece } from '../lazyPiece';

vi.mock('@/shared/ui/notify', () => ({ showWarning: vi.fn() }));
vi.mock('@/shared/i18n', () => ({ t: (key: string) => key }));

afterEach(() => vi.mocked(showWarning).mockClear());

describe('lazyPiece: a part of the grid loaded for an action', () => {
  it('loaded in advance - at hand in the same event, one load for all', async () => {
    const load = vi.fn(() => Promise.resolve({ run: 1 }));
    const piece = lazyPiece(load, 'grid.pasteNotLoaded');
    expect(piece.now()).toBeNull();

    piece.preload();
    await vi.waitFor(() => expect(piece.now()).toEqual({ run: 1 }));
    await expect(piece.get()).resolves.toEqual({ run: 1 });
    expect(load).toHaveBeenCalledTimes(1);
  });

  it('a failed load in advance is silent; at the action it is said, and the next try loads again', async () => {
    const load = vi.fn<() => Promise<{ run: number }>>().mockRejectedValueOnce(new Error('offline')).mockRejectedValueOnce(new Error('offline')).mockResolvedValue({ run: 2 });
    const piece = lazyPiece(load, 'grid.pasteNotLoaded');

    piece.preload();
    await vi.waitFor(() => expect(load).toHaveBeenCalledTimes(1));
    await Promise.resolve();
    expect(showWarning).not.toHaveBeenCalled();

    await expect(piece.get()).resolves.toBeNull();
    expect(showWarning).toHaveBeenCalledExactlyOnceWith('grid.pasteNotLoaded');

    await expect(piece.get()).resolves.toEqual({ run: 2 });
    expect(showWarning).toHaveBeenCalledTimes(1);
  });

  it.each(['grid.pasteNotLoaded', 'grid.goToCellNotLoaded'])('%s is in the catalog in en, ru and kz', (key) => {
    const sql = readFileSync(path.resolve(process.cwd(), '../Ecr.Infrastructure/Persistence/Sql/seed/features/GRID-lazy-pieces.sql'), 'utf8');
    const languages = [...sql.matchAll(/\(N'([^']+)',\s*N'(en|ru|kz)', N'[^']+'/g)].filter((row) => row[1] === key).map((row) => row[2]);
    expect(languages.sort()).toEqual(['en', 'kz', 'ru']);
  });
});
