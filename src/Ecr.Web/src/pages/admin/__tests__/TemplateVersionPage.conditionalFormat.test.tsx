import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { MantineProvider } from "@mantine/core";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { theme } from "@/shared/theme/theme";
import { loadCatalog } from "@/shared/i18n";
import { TemplateVersionPage } from "@/pages/admin/TemplateVersionPage";

/**
 * Conditional formatting on the version page (`FV-2.7`): the page only mounts
 * `ConditionalFormatPanel`, which itself reads the rules (`GET …/conditional-formats`,
 * set version in `ETag`) and saves them as a whole set (`PUT` with `If-Match`).
 * Unit coverage of the panel - `ConditionalFormatPanel.test.tsx`; here - the wiring through
 * the page: the table button, the modal, the draft edit permission.
 *
 * ⛔ Mutation proof (checked by hand 2026-10-05): remove `...next.base.others`
 * from the merge in the panel's `save` - "rules of other tables are not lost" goes red; in
 * `saveConditionalFormats` do not send `If-Match` - the header check goes red;
 * remove `canEditSheets &&` around the "Conditional formatting" button - "frozen" goes red.
 */

const column = (id: number, code: string, ordinal: number): unknown => ({
  id,
  code,
  dataType: "Decimal",
  displayFormat: null,
  headerL10n: { values: { en: code } },
  isHidden: false,
  isReadOnly: false,
  isRequired: false,
  ordinal,
  unitSymbol: null,
  formulaExpression: null,
  formulaDialect: null,
});

const structure = {
  isEditable: true,
  presentationRevision: 0,
  groupRules: [],
  templateVersionId: 1,
  sheets: [
    {
      id: 1,
      code: "SHEET",
      nameL10n: { values: { en: "Sheet" } },
      isMandatory: true,
      isVisible: true,
      ordinal: 1,
      sheetGroup: null,
      tables: [
        {
          id: 10,
          code: "T10",
          nameL10n: { values: { en: "Table 10" } },
          layoutKind: "Static",
          maxDynamicRows: null,
          ordinal: 1,
          rowMode: "Fixed",
          columns: [column(100, "AAA", 0), column(101, "BBB", 1)],
          rows: [],
        },
        // L9-22: a column of another table of THE SAME version - its rule is not an "orphan" but "foreign": it must go in the PUT.
        {
          id: 20,
          code: "T20",
          nameL10n: { values: { en: "Table 20" } },
          layoutKind: "Static",
          maxDynamicRows: null,
          ordinal: 2,
          rowMode: "Fixed",
          columns: [column(200, "ZZZ", 0)],
          rows: [],
        },
      ],
    },
  ],
};

const stored = [
  {
    columnCode: "AAA",
    operator: "gt",
    value: "100",
    valueTo: null,
    backgroundHex: "#ff0000",
    foregroundHex: null,
    isBold: false,
  },
  {
    columnCode: "ZZZ",
    operator: "empty",
    value: null,
    valueTo: null,
    backgroundHex: null,
    foregroundHex: "#00ff00",
    isBold: true,
  },
  // L9-22: there is no "GONE" column in the version (it was deleted) - the orphan rule does not return in the PUT.
  {
    columnCode: "GONE",
    operator: "empty",
    value: null,
    valueTo: null,
    backgroundHex: "#0000ff",
    foregroundHex: null,
    isBold: false,
  },
];

const Etag = '"cf-v7"';

function json(body: unknown, status = 200, headers: Record<string, string> = {}): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { "Content-Type": "application/json", ...headers },
  });
}

let puts: { rules: unknown[]; ifMatch: string | null }[] = [];

function stubFetch(versionStatus: string): void {
  puts = [];
  vi.stubGlobal(
    "fetch",
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);

      if (url.includes("/conditional-formats")) {
        if (init?.method === "PUT") {
          const body = JSON.parse(String(init.body)) as { rules: unknown[] };
          const headers = new Headers(init.headers);
          puts.push({ rules: body.rules, ifMatch: headers.get("If-Match") });
          return json(body.rules, 200, { ETag: '"cf-v8"' });
        }
        return json(stored, 200, { ETag: Etag });
      }
      if (url.includes("/ui-strings/"))
        return json({ languageCode: "en", revision: 1, strings: {} });
      if (url.includes("/me")) {
        return json({
          userId: 0,
          userName: "test",
          language: "en",
          permissions: ["Template.View", "Template.Edit"],
          isSimulation: false,
        });
      }
      // ⚠ "Frozen" here is `isEditable: false` from the structure: it is computed by the server,
      // and it is what enables `canEditSheets`, not the status in the version list.
      if (url.includes("/structure"))
        return json({ ...structure, isEditable: versionStatus === "Draft" });
      if (url.includes("/versions?limit=")) {
        return json({
          items: [
            {
              id: 1,
              version: "1.0.0.0",
              status: versionStatus,
              presentationRevision: 0,
              clonedFromVersionId: null,
              publishedAt: null,
            },
          ],
          nextCursor: null,
          totalCount: null,
        });
      }

      return json([]);
    }),
  );
}

async function openEditor(versionStatus: string): Promise<void> {
  stubFetch(versionStatus);
  await loadCatalog("en", "public");
  await loadCatalog("en", "private");

  render(
    <MantineProvider theme={theme}>
      <QueryClientProvider
        client={
          new QueryClient({ defaultOptions: { queries: { retry: false } } })
        }
      >
        <MemoryRouter initialEntries={["/admin/templates/1/versions/1"]}>
          <Routes>
            <Route
              path="/admin/templates/:id/versions/:versionId"
              element={<TemplateVersionPage />}
            />
          </Routes>
        </MemoryRouter>
      </QueryClientProvider>
    </MantineProvider>,
  );

  // UI-36: the first table is open in the workspace right away.
  await screen.findByText("(AAA)");
  await waitFor(() =>
    expect(screen.queryAllByRole("table").length).toBeGreaterThan(0),
  );
  if (versionStatus !== "Draft") return;
  fireEvent.click(
    screen.getByRole("button", { name: /conditionalFormat\.title/ }),
  );
}

beforeEach(() => {
  vi.stubGlobal(
    "ResizeObserver",
    class {
      observe(): void {}
      unobserve(): void {}
      disconnect(): void {}
    },
  );
});

afterEach(() => {
  vi.unstubAllGlobals();
});

describe("TemplateVersionPage — умовне форматування (ФВ-2.7)", () => {
  it("підтягує збережені правила й шле PUT з If-Match; правила інших таблиць не губляться, порожнє — null", async () => {
    await openEditor("Draft");

    const value = await screen.findByRole("textbox", {
      name: /conditionalFormat\.value(?!To)/,
    });
    expect((value as HTMLInputElement).value).toBe("100");

    fireEvent.change(value, { target: { value: "200" } });
    fireEvent.click(
      screen.getByRole("button", { name: /conditionalFormat\.save/ }),
    );

    await waitFor(() => expect(puts).toHaveLength(1));
    expect(puts[0]?.ifMatch).toBe(Etag);
    // Guarantee: a rule of ANOTHER table (ZZZ) is not lost and not changed, the "orphan" (GONE) does not return,
    // the changed rule goes with the new value.
    // ⚠ Order is the ORIGINAL order of the set (AAA, ZZZ): since L6 (P2-3) PUT leaves foreign/scoped rules
    // in their places (`mergeForSave`), instead of putting them first. Earlier this had [ZZZ, AAA] - an artifact of "foreign rules
    // at the start", which changed Ordinal and thereby silently changed the priority of rules of one column. Priority within a
    // column = order in the set; between different columns the order of the value does not matter. The order of rules of ONE column
    // is fixed by mergeForSave in ConditionalFormatPanel.test.tsx ("scope" stays in its place).
    expect(puts[0]?.rules).toEqual([
      {
        columnCode: "AAA",
        operator: "gt",
        value: "200",
        valueTo: null,
        backgroundHex: "#ff0000",
        foregroundHex: null,
        isBold: false,
      },
      stored[1],
    ]);
  });

  it("заморожена версія: кнопки правил і збереження немає", async () => {
    await openEditor("Published");

    // ⚠ The panel inside the modal always opens with `canEdit`, and the button
    // "Conditional formatting" is present only where structure editing is allowed:
    // for a frozen version the modal is unreachable, saving is impossible.
    expect(
      screen.queryByRole("button", { name: /conditionalFormat\.title/ }),
    ).toBeNull();
    expect(
      screen.queryByRole("button", { name: /conditionalFormat\.save/ }),
    ).toBeNull();
    expect(puts).toHaveLength(0);
  });
});
