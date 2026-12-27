import { describe, expect, it } from 'vitest';
import { collectionRunErrorText } from '@/features/integration/collectionRunMessage';

/**
 * U12: розбір причини прогону збору. Каталог у тесті порожній, тож `t()`
 * повертає позначку `⟦ключ (параметри)⟧` — саме по ній і видно, що рядок
 * розібрано як конверт, а не показано сирим.
 */
describe('collectionRunErrorText', () => {
  it('конверт із вкладеною причиною резолвиться через каталог, {message} — вкладена', () => {
    const raw = JSON.stringify({
      k: 'jobs.collectionRunReason',
      p: { code: 'ECR-INT-0503' },
      i: { k: 'jobs.collectionSourceUnavailable' },
    });

    expect(collectionRunErrorText(raw)).toBe(
      '⟦jobs.collectionRunReason (code=ECR-INT-0503, message=⟦jobs.collectionSourceUnavailable ()⟧)⟧',
    );
  });

  it('відмова в автентифікації і покинутий прогін — теж через каталог', () => {
    expect(
      collectionRunErrorText(
        JSON.stringify({ k: 'jobs.collectionAuthRefused', p: { sourceCode: 'STACK-1', detail: '' } }),
      ),
    ).toBe('⟦jobs.collectionAuthRefused (sourceCode=STACK-1, detail=)⟧');
    expect(collectionRunErrorText(JSON.stringify({ k: 'jobs.collectionAbandoned' }))).toBe(
      '⟦jobs.collectionAbandoned ()⟧',
    );
  });

  it('власна відмова адаптера з кодом каталогу резолвиться вкладеним ключем із параметрами', () => {
    // ⛔ До фіксу збирач писав сюди `ECR-INT-0503` + `jobs.collectionSourceError`
    // з українським реченням адаптера. Тепер — код і ключ самої відмови; без
    // гілки в `render` цей ключ дав би `null`, і вся причина лишилася б сирим JSON.
    const raw = JSON.stringify({
      k: 'jobs.collectionRunReason',
      p: { code: 'ECR-INT-0422' },
      i: {
        k: 'err.ECR-INT-0422.timestampUnreadable',
        p: { dataSource: 'PIAF', sourcePath: 'tagA', valueType: 'NULL' },
      },
    });

    expect(collectionRunErrorText(raw)).toBe(
      '⟦jobs.collectionRunReason (code=ECR-INT-0422, message=⟦err.ECR-INT-0422.timestampUnreadable (dataSource=PIAF, sourcePath=tagA, valueType=NULL)⟧)⟧',
    );
  });

  it('неоднозначне ім’я елемента (AN-81) резолвиться, а не лишається сирим JSON (Y4-02)', () => {
    const raw = JSON.stringify({
      k: 'jobs.collectionRunReason',
      p: { code: 'ECR-INT-0422' },
      i: {
        k: 'err.ECR-INT-0422.elementNameAmbiguous',
        p: { dataSource: 'PI-SQL', sourcePath: 'Stack1|Flow' },
      },
    });

    expect(collectionRunErrorText(raw)).toBe(
      '⟦jobs.collectionRunReason (code=ECR-INT-0422, message=⟦err.ECR-INT-0422.elementNameAmbiguous (dataSource=PI-SQL, sourcePath=Stack1|Flow)⟧)⟧',
    );
  });

  it('з логіном і паролем відмова відкриття без повтору (P-1126-SRCCRED, H2) резолвиться, а не лишається JSON', () => {
    const raw = JSON.stringify({
      k: 'jobs.collectionRunReason',
      p: { code: 'ECR-INT-0503' },
      i: { k: 'err.ECR-INT-0503.connectFailedNoRetry', p: { dataSource: 'PI-SQL' } },
    });

    expect(collectionRunErrorText(raw)).toBe(
      '⟦jobs.collectionRunReason (code=ECR-INT-0503, message=⟦err.ECR-INT-0503.connectFailedNoRetry (dataSource=PI-SQL)⟧)⟧',
    );
  });

  it('b29: сирий збій джерела й збій прогону — ключі з параметрами, а не англійський текст (adapters-language)', () => {
    const http = JSON.stringify({
      k: 'jobs.collectionRunReason',
      p: { code: 'ECR-INT-0503' },
      i: { k: 'jobs.collectionSourceHttp', p: { status: '503', correlation: 'c1' } },
    });
    expect(collectionRunErrorText(http)).toBe(
      '⟦jobs.collectionRunReason (code=ECR-INT-0503, message=⟦jobs.collectionSourceHttp (status=503, correlation=c1)⟧)⟧',
    );

    for (const key of ['jobs.collectionSourceDatabase', 'jobs.collectionSourceUnexpected']) {
      expect(collectionRunErrorText(JSON.stringify({ k: key, p: { correlation: 'c1' } }))).toBe(
        `⟦${key} (correlation=c1)⟧`,
      );
    }

    for (const key of ['jobs.collectionRunFailedInternal', 'jobs.collectionCloseFailedInternal']) {
      expect(collectionRunErrorText(JSON.stringify({ k: key, p: { type: 'X', code: 'ECR-SYS-0500', run: '77' } }))).toBe(
        `⟦${key} (type=X, code=ECR-SYS-0500, run=77)⟧`,
      );
    }

    const rule = JSON.stringify({
      k: 'jobs.collectionRuleFailedKeyed',
      p: { code: 'ECR-INT-0422' },
      i: { k: 'err.ECR-INT-0422.sourceUnitMismatch', p: { sourcePath: 'tagA' } },
    });
    expect(collectionRunErrorText(rule)).toBe(
      '⟦jobs.collectionRuleFailedKeyed (code=ECR-INT-0422, message=⟦err.ECR-INT-0422.sourceUnitMismatch (sourcePath=tagA)⟧)⟧',
    );
  });

  // G01-E9. Red before the fix: the sentence had the number of the unit in the catalogue.
  it('the declared unit is named by its code', () => {
    const run = JSON.stringify({
      k: 'jobs.collectionRuleFailedKeyed',
      p: { code: 'ECR-INT-0422' },
      i: { k: 'err.ECR-INT-0422.sourceUnitMismatch', p: { sourcePath: 'tagA', declaredUnitId: '6', declaredUnitCode: 'kg' } },
    });
    expect(collectionRunErrorText(run)).toContain('declaredUnitId=kg');
  });

  it('подія `SourceDataRefused` — два рівні вкладення, кожен через каталог', () => {
    const raw = JSON.stringify({
      k: 'coverageEvents.sourceDataRefused',
      p: { path: 'tagA', from: 'F', to: 'T', key: 'ABC' },
      i: {
        k: 'jobs.collectionRunReason',
        p: { code: 'ECR-INT-0422' },
        i: { k: 'err.ECR-INT-0422.timestampUnreadable', p: { sourcePath: 'tagA' } },
      },
    });

    expect(collectionRunErrorText(raw)).toBe(
      '⟦coverageEvents.sourceDataRefused (path=tagA, from=F, to=T, key=ABC, message=⟦jobs.collectionRunReason (code=ECR-INT-0422, message=⟦err.ECR-INT-0422.timestampUnreadable (sourcePath=tagA)⟧)⟧)⟧',
    );
  });

  it.each([
    ['coverageEvents.periodClosed', { state: 'Closed' }, 'state=Closed'],
    ['coverageEvents.periodMissing', undefined, ''],
    ['coverageEvents.pointCeiling', { field: 'F1', limit: '5000' }, 'field=F1, limit=5000'],
    ['coverageEvents.keptManual', { cell: 'r1:c2' }, 'cell=r1:c2'],
    ['coverageEvents.keptManualCells', { count: '2', cells: 'r1:c1, r1:c2' }, 'count=2, cells=r1:c1, r1:c2'],
    ['coverageEvents.writeConflict', { cell: 'r1:c2' }, 'cell=r1:c2'],
    ['coverageEvents.needsConfirmation', { cell: 'r1:c2' }, 'cell=r1:c2'],
    [
      'coverageEvents.partialCoverage',
      { field: 'F1', mapId: '7', percentGood: '60', min: '95' },
      'field=F1, mapId=7, percentGood=60, min=95',
    ],
    ['coverageEvents.noData', { field: 'F1', mapId: '7' }, 'field=F1, mapId=7'],
    [
      'coverageEvents.rowWindowStale',
      { rowKey: 'R1', mapId: '7', status: 'NoData' },
      'rowKey=R1, mapId=7, status=NoData',
    ],
    ['coverageEvents.approvedMonth', { cell: 'R1:T', value: '12.5', months: '202601' }, 'cell=R1:T, value=12.5, months=202601'],
    ['coverageEvents.doubleMapping', { cell: 'R1:T', mappings: 'F1 (№1), F2 (№2)', used: 'F2 (№2)' }, 'cell=R1:T, mappings=F1 (№1), F2 (№2), used=F2 (№2)'],
    ['coverageEvents.cellRejected', { cell: 'R1:T', code: 'ECR-CELL-0422' }, 'cell=R1:T, code=ECR-CELL-0422'],
    [
      'coverageEvents.documentsNotWritten',
      { documents: 'DOC-1 (7)', count: '1', code: 'ECR-SYS-0500' },
      'documents=DOC-1 (7), count=1, code=ECR-SYS-0500',
    ],
    ['coverageEvents.eventWriteFailed', { eventId: '7', reason: 'нема доступу' }, 'eventId=7, reason=нема доступу'],
    ['coverageEvents.eventWritePartial', { eventId: '7', rowKey: 'R1' }, 'eventId=7, rowKey=R1'],
    ['coverageEvents.eventRowNotCreated', { eventId: '7', rowKey: 'R1' }, 'eventId=7, rowKey=R1'],
    ['coverageEvents.eventRemovalSourceEmpty', { count: '3' }, 'count=3'],
    ['coverageEvents.eventTemplateOverlap', { eventId: '7', template: 'A', other: 'B' }, 'eventId=7, template=A, other=B'],
    [
      'coverageEvents.eventsSameStart',
      { event: 'Flare', eventId: '7', other: 'Flare', otherId: '8', start: '2026-01-28T09:09:20Z', element: 'UNIT A' },
      'event=Flare, eventId=7, other=Flare, otherId=8, start=2026-01-28T09:09:20Z, element=UNIT A',
    ],
    [
      'coverageEvents.eventTwoRows',
      { event: 'Flare', eventId: '7', rowKey: 'EF-1', otherRowKey: 'EF-7' },
      'event=Flare, eventId=7, rowKey=EF-1, otherRowKey=EF-7',
    ],
    [
      'coverageEvents.eventNoTemplateTakes',
      { event: 'Flare', eventId: '7', templates: 'Flare_Manual (Category = V8)', rowKey: 'EF-7', table: 'T', document: 'D-1' },
      'event=Flare, eventId=7, templates=Flare_Manual (Category = V8), rowKey=EF-7, table=T, document=D-1',
    ],
    [
      'coverageEvents.eventsNoTemplateTakes',
      { count: '8', templates: 'Flare_Manual (Category = V8)', rows: 'EF-7, EF-8', table: 'T', document: 'D-1' },
      'count=8, templates=Flare_Manual (Category = V8), rows=EF-7, EF-8, table=T, document=D-1',
    ],
    ['coverageEvents.eventRemovalKeptManual', { eventId: '7', rowKey: 'R1' }, 'eventId=7, rowKey=R1'],
    ['coverageEvents.eventRemovalLimit', { count: '30', limit: '10', linked: '40' }, 'count=30, limit=10, linked=40'],
    [
      'coverageEvents.eventRemovalSheetSubmitted',
      { eventId: '7', rowKey: 'R1', status: 'Submitted' },
      'eventId=7, rowKey=R1, status=Submitted',
    ],
    [
      'coverageEvents.eventsTruncated',
      { count: '2000', pages: '10', after: '2026-01-28T09:00:00Z' },
      'count=2000, pages=10, after=2026-01-28T09:00:00Z',
    ],
    // L3-05: адаптер Sql відмовив політикою адреси до з'єднання.
    ['err.ECR-INT-0503.endpointForbidden', { dataSource: 'FLERT' }, 'dataSource=FLERT'],
    ['err.ECR-INT-0503.endpointDriverNotAllowed', { dataSource: 'FLERT' }, 'dataSource=FLERT'],
  ])('подія покриття від задачі `%s` резолвиться через каталог, а не лишається JSON', (k, p, shown) => {
    // Без гілки в `render` ключ дав би `null` і в таблиці лишився б сирий JSON.
    const raw = JSON.stringify(p === undefined ? { k } : { k, p });

    expect(collectionRunErrorText(raw)).toBe(`⟦${k} (${shown})⟧`);
  });

  it('старий рядок (сирий текст до U12) — як є', () => {
    expect(collectionRunErrorText('ECR-INT-0503: джерело недоступне')).toBe(
      'ECR-INT-0503: джерело недоступне',
    );
  });

  it('невідомий ключ або не-конверт у JSON — сирий рядок, а не вгаданий переклад', () => {
    const unknown = JSON.stringify({ k: 'jobs.somethingNewer', p: { a: '1' } });
    expect(collectionRunErrorText(unknown)).toBe(unknown);

    const unknownInner = JSON.stringify({ k: 'jobs.collectionRunReason', i: { k: 'jobs.somethingNewer' } });
    expect(collectionRunErrorText(unknownInner)).toBe(unknownInner);

    expect(collectionRunErrorText('{not json')).toBe('{not json');
    expect(collectionRunErrorText('{"x":1}')).toBe('{"x":1}');
  });
});

/**
 * AN-95: подія синку довідника несе ключ каталогу в `Details` рядком `name=value; …`, а не конвертом.
 *
 * ⛔ Мутаційний доказ: прибери `keyedDetailsText` з `collectionRunErrorText` — повертається сирий рядок з
 * `reason=codeModeManual`, і перший тест червоніє.
 */
describe('collectionRunErrorText: деталі події синку з messageKey (AN-95)', () => {
  const raw =
    'element=F-101; error=ECR-REG-0422; messageKey=err.ECR-REG-0422.codeModeManualNoAutoCreate; reason=codeModeManual; key=element=F-101; entry=; field=';

  it('ключ резолвиться через каталог, елемент лишається названим, службові частини зникають', () => {
    // Каталог у тесті порожній: `t()` дає `⟦ключ (підстановки)⟧` — по ньому видно, що ключ резолвився.
    expect(collectionRunErrorText(raw)).toBe(
      '⟦err.ECR-REG-0422.codeModeManualNoAutoCreate (element=F-101)⟧ (element=F-101)',
    );
  });

  it('невідомий ключ — сирий рядок, а не вгаданий переклад', () => {
    const unknown = 'element=F-1; messageKey=err.ECR-XXX-0000.nobodyKnowsThis; key=element=F-1';

    expect(collectionRunErrorText(unknown)).toBe(unknown);
  });
});
