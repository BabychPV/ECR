import { expect, type APIRequestContext } from '@playwright/test';

/**
 * ✎ integ-source-delete-cascade: прибирання тестового з'єднання тим самим шляхом, що й у людини — перегляд наслідків
 * (`GET …/delete-impact`), потім `DELETE` з `If-Match` версії перегляду, назвою, причиною й хешем наслідків. З'єднання
 * йде в кошик (стирання — задачею після утримання); код лишається зайнятим до стирання, тож спеки беруть унікальні коди.
 */
export async function removeDataSource(request: APIRequestContext, id: number): Promise<void> {
  const impactResponse = await request.get(`/api/v1/data-sources/${String(id)}/delete-impact`);
  expect(impactResponse.ok(), `наслідки видалення з'єднання: ${impactResponse.status()}`).toBe(true);
  const impact = (await impactResponse.json()) as { name: string; version: string; impactHash: string };

  const removed = await request.delete(`/api/v1/data-sources/${String(id)}`, {
    headers: { 'If-Match': `"${impact.version}"` },
    data: { confirmName: impact.name, reason: 'e2e cleanup', impactHash: impact.impactHash },
  });
  expect(removed.status(), `прибирання з'єднання: ${await removed.text()}`).toBe(202);
}
