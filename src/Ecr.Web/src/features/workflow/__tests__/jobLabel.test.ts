import { describe, it, expect } from 'vitest';
import { humanizeJobId, jobKindLabel, rawJobId } from '../jobLabel';

/**
 * Audit pass 8, lane6, item 8: toasts and the `/admin/jobs` list showed raw
 * .NET names literally — `IRecalculationJob#...`,
 * `Ecr.Application.Ports.IRecalculationJob`. The fix is cosmetic rendering,
 * with no change to `jobId`/`jobCode` in storage or the API.
 *
 * ⛔ These tests do not load the string catalog (like the rest of the client
 * component tests) — so `t()` returns a marked key
 * (`⟦jobs.kind.recalculation⟧`), not a ready translation. The mutation proof is the
 * same: what matters is that the function RETURNED SOMETHING OTHER than the raw `.NET` type, not
 * a specific translation (the catalog itself proves that — `09-seed.sql`).
 */
describe('jobKindLabel', () => {
  it("перетворює повне ім'я типу на ключ каталогу", () => {
    expect(jobKindLabel('Ecr.Application.Ports.IRecalculationJob')).toBe(
      '⟦jobs.kind.recalculation⟧',
    );
  });

  it('перетворює просте ім\'я типу (без namespace) так само', () => {
    expect(jobKindLabel('ICollectionJob')).toBe('⟦jobs.kind.collection⟧');
  });

  it('синк подій джерела має власну назву, а не сирий тип', () => {
    expect(jobKindLabel('Ecr.Application.Ports.ISourceEventSyncJob')).toBe(
      '⟦jobs.kind.sourceEventSync⟧',
    );
  });

  it('підтягування вікон рядків з PI має власну назву, а не сирий тип', () => {
    expect(jobKindLabel('Ecr.Application.Ports.IRowWindowFetchJob')).toBe(
      '⟦jobs.kind.rowWindowFetch⟧',
    );
  });

  it.each([
    ['NotificationJob', 'notification'],
    ['PeriodStateJob', 'periodState'],
    ['RowWindowRefetchJob', 'rowWindowRefetch'],
    ['ProjectRolloverJob', 'projectRollover'],
    ['ProjectAutoArchiveJob', 'projectAutoArchive'],
    ['Ecr.Infrastructure.Jobs.ArchiveJob', 'archive'],
    ['Ecr.Infrastructure.Jobs.ArchiveTransferJob', 'archiveTransfer'],
    ['PartitionCheckJob', 'partitionCheck'],
    ['Ecr.Infrastructure.Jobs.ConsistencyCheckJob', 'consistencyCheck'],
    ['RegistrySyncJob', 'registrySync'],
    ['Ecr.Infrastructure.Jobs.OrphanScanJob', 'orphanScan'],
    ['ReportRetentionJob', 'reportRetention'],
    ['SubmissionSnapshotRetentionJob', 'submissionSnapshotRetention'],
    ['DatasetRangeCheckJob', 'datasetRangeCheck'],
    ['SupersededResultsSweepJob', 'supersededResultsSweep'],
    ['FlertCompositionSyncJob', 'flertCompositionSync'],
    ['IFlertCompositionSyncJob', 'flertCompositionSync'],
    ['ISourceDeletionPurgeJob', 'sourceDeletionPurge'],
  ])('FP-7: повторювана задача конкретного класу %s має людську назву, а не сирий тип', (type, key) => {
    expect(jobKindLabel(type)).toBe(`⟦jobs.kind.${key}⟧`);
  });

  it('невідомий тип — читабельна назва зі складових імені, а не ім\'я класу', () => {
    expect(jobKindLabel('Ecr.Application.Ports.ISomeNewJob')).toBe('Some new');
    expect(jobKindLabel('Ecr.Infrastructure.Jobs.SomeOtherSyncJob')).toBe('Some other sync');
  });

  it('ім\'я без обгортки I…Job лишається цілим словом', () => {
    expect(jobKindLabel('Thing')).toBe('Thing');
    expect(jobKindLabel('Job')).toBe('Job');
  });
});

describe('humanizeJobId', () => {
  it('лишає GUID екземпляра, заміняючи лише тип на людський підпис', () => {
    const guid = 'a1b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4';
    expect(humanizeJobId(`IRecalculationJob-${guid}`)).toBe(`⟦jobs.kind.recalculation⟧-${guid}`);
  });

  it(
    // ⛔ Mutation proof: a string that does NOT match the `Type-GUID32` format
    // (a repeating job, `Type:fingerprint`) is returned UNCHANGED — otherwise
    // a regular expression weakened to "anything with a hyphen" would substitute
    // an invented text for an unknown format.
    'невідомий формат (повторювана задача) — без змін',
    () => {
      expect(humanizeJobId('IFormulaRecalculationJob:9f8e7d')).toBe(
        'IFormulaRecalculationJob:9f8e7d',
      );
    },
  );

  it('невідомий тип у знайомому форматі — jobId без змін', () => {
    const guid = 'a1b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4';
    expect(humanizeJobId(`ISomeNewJob-${guid}`)).toBe(`ISomeNewJob-${guid}`);
  });

  it(
    // ⛔ Mutation proof: remove the `TargetedIdPattern` branch in `humanizeJobId` —
    // a merged Quartz job again shows `ISourceEventSyncJob~…` on `/admin/jobs`.
    'постановка з ціллю (Тип~ціль~GUID) — тип замінено, ціль і GUID дослівно',
    () => {
      const guid = 'a1b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4';
      expect(humanizeJobId(`ISourceEventSyncJob~source-events-e7~${guid}`)).toBe(
        `⟦jobs.kind.sourceEventSync⟧~source-events-e7~${guid}`,
      );
    },
  );

  it('постановка з ціллю невідомого типу — без змін', () => {
    const id = 'ISomeNewJob~t1~a1b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4';
    expect(humanizeJobId(id)).toBe(id);
  });
});

describe('rawJobId', () => {
  const guid = 'a1b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4';

  it(
    // ⛔ Mutation proof: JobsPage without rawJobId sends the toast's label as is —
    // the server does not know `Recalculation-…` and gives 404 (scenario N-K1, step 2).
    'номер задачі з тоста повертається до сирого jobId',
    () => {
      expect(rawJobId(humanizeJobId(`IRecalculationJob-${guid}`))).toBe(`IRecalculationJob-${guid}`);
    },
  );

  it('злита задача з ціллю — так само, ціль лишається дослівно', () => {
    const raw = `ISourceEventSyncJob~SRC-1~${guid}`;
    expect(rawJobId(`  ${humanizeJobId(raw)} `)).toBe(raw);
  });

  it('сирий jobId і невідомий вигляд — без змін (лише обрізано пробіли)', () => {
    expect(rawJobId(` IRecalculationJob-${guid} `)).toBe(`IRecalculationJob-${guid}`);
    expect(rawJobId('IFormulaRecalculationJob:9f8e7d')).toBe('IFormulaRecalculationJob:9f8e7d');
    expect(rawJobId(`⟦jobs.kind.recalculation⟧-short`)).toBe(`⟦jobs.kind.recalculation⟧-short`);
  });
});
