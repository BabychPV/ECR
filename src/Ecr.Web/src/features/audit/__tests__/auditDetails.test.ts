import { describe, expect, it } from 'vitest';
import { auditDetails, auditDetailsText, humanizeDetailKey } from '@/features/audit/auditDetails';
import { jobKindLabel } from '@/features/workflow/jobLabel';

/**
 * ✎ debt-1109 x10: security journal «Details» — readable pairs instead of raw JSON.
 * Mutation: return `raw` for an object — the first two tests go red.
 */
describe('auditDetailsText', () => {
  it('об’єкт — пари «ключ: значення», масив через кому', () => {
    expect(auditDetailsText('{"roleId":7,"added":["Doc.Read","Doc.Write"],"removed":[]}')).toBe(
      'roleId: 7 · added: Doc.Read, Doc.Write · removed: —',
    );
  });

  it('вкладене — ключ через крапку, null — тире', () => {
    expect(auditDetailsText('{"user":{"id":3,"name":"ann"},"reason":null}')).toBe('user.id: 3 · user.name: ann · reason: —');
  });

  // ✎ debt-1110: change of reference record values (`RegistryValueChanged`) — an array of objects, with deeper nesting.
  // Mutation: return `JSON.stringify(item)` for an object in `scalar` — red.
  it('масив об’єктів і вкладене глибше — читабельно, без сирого JSON', () => {
    const text = auditDetailsText(
      '{"registryDefId":5,"entryId":9,"changes":[{"field":"NAME","oldValue":"A","newValue":"B"},{"field":"QTY","oldValue":null,"newValue":"3"}]}',
    );
    expect(text).toBe(
      'registryDefId: 5 · entryId: 9 · changes: (field: NAME, oldValue: A, newValue: B); (field: QTY, oldValue: —, newValue: 3)',
    );
    expect(text).not.toMatch(/[{}"]/);
    expect(auditDetailsText('{"a":[{"b":{"c":[1,2]},"d":[]}]}')).toBe('a: (b: (c: 1, 2), d: —)');
  });

  // ✎ P-1124-4: live screen — «jobId: IConsistencyCheckJob-9e3d… · reason: oji». The task identifier — by the task kind
  // name, the correlation GUID — out of the main text altogether; both stay in `technical`.
  // Mutation: remove the `JobIdPattern` branch — red (the text again has a class name with a GUID).
  it('jobId задачі — назва виду задачі, GUID — у technical, не в тексті', () => {
    const view = auditDetails(
      '{"jobId":"IConsistencyCheckJob-9e3d9be36c654521a03734c933b50263","reason":"oji","correlationId":"0f8fad5b-d9cb-469f-a165-70867728950e"}',
    );
    // The task kind label — from the catalog (`jobs.kind.consistencyCheck`, «Consistency check»); the test does not load the catalog.
    expect(view.text).toBe(`job: ${jobKindLabel('IConsistencyCheckJob')} · reason: oji`);
    expect(view.text).not.toMatch(/9e3d|IConsistency|0f8fad5b/u);
    expect(view.technical).toStrictEqual([
      'IConsistencyCheckJob-9e3d9be36c654521a03734c933b50263',
      '0f8fad5b-d9cb-469f-a165-70867728950e',
    ]);
    // An ordinary numeric identifier stays in the text: it is short and meaningful (role no. 7).
    expect(auditDetails('{"roleId":7}').text).toBe('roleId: 7');
  });

  // ✎ AC-3 (C-10). Mutation: return `name: part.name` without `humanizeDetailKey` — red (again `roleId`).
  it('pairs — назви словами: camelCase розкладено, вкладене через « · »', () => {
    expect(auditDetails('{"roleId":7,"added":["Doc.Read"],"user":{"displayName":"ann"}}').pairs).toStrictEqual([
      { name: 'Role id', value: '7' },
      { name: 'Added', value: 'Doc.Read' },
      { name: 'User · display name', value: 'ann' },
    ]);
    expect(humanizeDetailKey('failed_login-count')).toBe('Failed login count');
    // Not a JSON object — no pairs, `text` stays as is.
    expect(auditDetails('plain text').pairs).toStrictEqual([]);
    expect(auditDetails(null).pairs).toStrictEqual([]);
  });

  // F183. Mutation: remove the name of its own - red (`Typed not recognised` says nothing to a person).
  it('a move names the columns with typed numbers at risk in the words of the preview, and only when there are any', () => {
    expect(auditDetails('{"documents":3,"typedNotRecognised":["S1.T1.C8","S1.T1.C9"]}').pairs).toStrictEqual([
      { name: 'Documents', value: '3' },
      { name: '⟦documents.migrateKindTypedNotRecognised⟧', value: 'S1.T1.C8, S1.T1.C9' },
    ]);
    expect(auditDetails('{"documents":3,"typedNotRecognised":null}').pairs).toStrictEqual([{ name: 'Documents', value: '3' }]);
  });

  it('не об’єкт або зіпсований JSON — як є; порожньо — тире', () => {
    expect(auditDetailsText('plain text')).toBe('plain text');
    expect(auditDetailsText('[1,2]')).toBe('[1,2]');
    expect(auditDetailsText('{broken')).toBe('{broken');
    expect(auditDetailsText(null)).toBe('—');
    expect(auditDetailsText('{}')).toBe('—');
  });
});
