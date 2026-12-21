import { describe, expect, it } from 'vitest';
import {
  MaxPackageBytes,
  defaultExportVersion,
  exportableVersions,
  fallbackExportName,
  isImportable,
  issueText,
  parsePackageText,
  summarizeExport,
} from '../methodologyPackageModel';
import { Methodologies, PackageJson, planReport } from './methodologyPackageFixtures';

/**
 * Methodology package model: a file is filtered out BEFORE the request (size, JSON, format, version), choice of a version for export,
 * report row texts.
 *
 * ⛔ Mutations: remove the `legacy` branch in `parsePackageText` — a v1 formula package would go to the server; allow `unchanged` in
 * `isImportable` — the last test is red.
 */
describe('parsePackageText', () => {
  it('приймає пакет версії 2', () => {
    const parsed = parsePackageText(PackageJson, PackageJson.length);

    expect(parsed.ok).toBe(true);
  });

  it.each([
    ['tooLarge', PackageJson, MaxPackageBytes + 1],
    ['notJson', '{ not json', 10],
    ['notPackage', '[1,2]', 5],
    ['notPackage', JSON.stringify({ format: 'ecr-template-package', version: 1, methodologies: [{}] }), 10],
    ['notPackage', JSON.stringify({ format: 'ecr-methodology-package', version: '2', methodologies: [{}] }), 10],
    ['legacy', JSON.stringify({ format: 'ecr-methodology-package', version: 1, methodologies: [{}] }), 10],
    ['newer', JSON.stringify({ format: 'ecr-methodology-package', version: 3, methodologies: [{}] }), 10],
    ['empty', JSON.stringify({ format: 'ecr-methodology-package', version: 2, methodologies: [] }), 10],
    ['empty', JSON.stringify({ format: 'ecr-methodology-package', version: 2 }), 10],
  ])('відмова %s', (reason, text, size) => {
    expect(parsePackageText(text, size)).toEqual({ ok: false, reason });
  });
});

describe('версії для експорту', () => {
  it('лише скриптові, новіші першими; формульна методологія не має що вивантажити', () => {
    const [flare, , , formula] = Methodologies;

    expect(exportableVersions(flare!).map((version) => version.id)).toEqual([11, 10]);
    expect(exportableVersions(formula!)).toEqual([]);
    expect(defaultExportVersion(formula!)).toBeUndefined();
  });

  it('сама пропонується версія, чинна на сьогодні', () => {
    const [flare] = Methodologies;

    expect(defaultExportVersion(flare!, '2020-06-01')?.id).toBe(10);
    expect(defaultExportVersion(flare!, '2026-12-08')?.id).toBe(11);
    // None is in force yet — the newest.
    expect(defaultExportVersion(flare!, '2019-01-01')?.id).toBe(11);
  });

  it('запасне імʼя файлу має розширення пакета', () => {
    expect(fallbackExportName(new Date(2026, 11, 8))).toBe('methodologies-20261208.ecr-methodology.json');
  });
});

describe('звіт', () => {
  it('до імпорту годяться лише нова методологія і нова версія', () => {
    expect(planReport().items.filter(isImportable).map((item) => item.code)).toEqual(['FLARE', 'BOILER']);
  });

  it('відомий код — ключ каталогу, невідомий — текст сервера', () => {
    expect(issueText({ code: 'scriptHashMismatch', params: {}, detail: 'x' })).toBe('⟦methodologyPackage.issue.scriptHashMismatch⟧');
    expect(issueText({ code: 'somethingNewer', params: {}, detail: 'server text' })).toBe('server text');
  });

  it('зведення вивантаженого файлу: число методологій і зауваги; зіпсований файл не ламає', async () => {
    // jsdom has no `Blob.text()` — the reduction needs only this method.
    const blobOf = (text: string): Blob => ({ text: () => Promise.resolve(text) }) as Blob;
    const blob = blobOf(
      JSON.stringify({ methodologies: [{}, {}], warnings: [{ code: 'libraryNotIncluded', params: {}, detail: 'd' }] }),
    );

    expect(await summarizeExport(blob)).toEqual({
      count: 2,
      warnings: [{ code: 'libraryNotIncluded', params: {}, detail: 'd' }],
    });
    expect(await summarizeExport(blobOf('nope'))).toEqual({ count: 0, warnings: [] });
  });
});
