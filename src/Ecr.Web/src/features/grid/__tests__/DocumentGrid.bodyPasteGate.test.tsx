import { afterEach, describe, expect, it, vi } from "vitest";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { MantineProvider } from "@mantine/core";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import type { ColumnDto, TableSliceDto } from "@/api/types";
import { cancelAutosave } from "../autosave";
import { resetPending } from "../pendingStore";
import { DocumentGrid } from "../DocumentGrid";

/**
 * T4-02 (P1), coverage by a gate: Ctrl+V after closing the cell editor.
 *
 * ⛔ Why v1 (`e9028f0c`) passed all seven gates despite a hole with a risk of
 * data corruption (the "last active grid" was never reset — Ctrl+V from an
 * outside clipboard after a click beside the grid went into the grid):
 *  - `bodyPaste.test.ts` v1 tested `installBodyPasteRedirect` in isolation and
 *    only the scenarios "should paste" and "input field / modal is not touched";
 *    there was no scenario "clicked beside the grid → foreign Ctrl+V does NOT write";
 *  - `e2e/gridPasteAfterEditor.spec.ts` v1 had the same positive scenarios, and
 *    without a stand (`tools/e2e-stand.ps1`) it does not run in CI at all;
 *  - no test connected the listener with the grid's REAL `onPaste`, so the
 *    consequence (PATCH into foreign cells) was not visible at the vitest level.
 *
 * Here — the same path as in the app: the real `DocumentGrid`, the real
 * `installBodyPasteRedirect`, the real `trackSelection`, and the measure is the `PATCH`
 * bodies sent to the server. The RevoGrid stub sends a real `CustomEvent('focuscell')`
 * the way `revogr-overlay-selection` does (see `DocumentGrid.pasteAnchor.test.tsx`).
 *
 * ⚠ What stays with e2e (`e2e/gridPasteAfterEditor.spec.ts`, not run in CI
 * without a stand): there `pasteAtSelection` itself chooses the event target, so Chrome's
 * "target by text selection" rule (the root cause of T4-02) is still not checked
 * automatically by anyone. A scenario with a REAL Ctrl+V is needed:
 * `context.grantPermissions(['clipboard-read', 'clipboard-write'])`,
 * `navigator.clipboard.writeText('77')`, cell editor Enter/5/Esc,
 * `page.keyboard.press('Control+V')` -> exactly one PATCH r/C with value 77;
 * then a click on the header and `Control+V` again -> 0 PATCH.
 *
 * ⚠ Without "0 PATCH by timeout": after each foreign paste a
 * LEGITIMATE paste inside the grid is made (React `onPaste`), and it is checked that
 * only its value went in the PATCH — i.e. deterministically, without a clock.
 */
vi.mock("@revolist/react-datagrid", () => ({
  RevoGrid: () => (
    <div data-testid="revogrid-stub" tabIndex={0}>
      <button
        type="button"
        onClick={(event) =>
          event.currentTarget.dispatchEvent(
            new CustomEvent("focuscell", {
              bubbles: true,
              composed: true,
              detail: {
                rowType: "rgRow",
                colType: "rgCol",
                focus: { x: 1, y: 2 },
                end: { x: 1, y: 2 },
                range: { x: 1, y: 2, x1: 1, y1: 2 },
              },
            }),
          )
        }
      >
        focus-r3-c2
      </button>
    </div>
  ),
}));

function column(code: string, ordinal: number): ColumnDto {
  return {
    code,
    dataType: "Decimal",
    defaultValue: null,
    displayFormat: null,
    header: code,
    id: ordinal + 1,
    isReadOnly: false,
    isRequired: false,
    isRequiredByMethodology: false,
    lookupRegistryDefId: null,
    ordinal,
    unitId: null,
    unitSymbol: null,
  };
}

function sliceFixture(): TableSliceDto {
  return {
    cellConfirmations: {},
    cellPermissions: {},
    periodKey: 202609,
    tableInstanceId: 1,
    columns: [column("C1", 0), column("C2", 1), column("C3", 2)],
    rows: ["r1", "r2", "r3", "r4"].map((rowKey, index) => ({
      cells: { C1: `${rowKey}-1`, C2: `${rowKey}-2`, C3: `${rowKey}-3` },
      isOrphaned: false,
      label: null,
      ordinal: index,
      rowKey,
      rowVersion: `v${index}`,
      rowKind: "Item" as const,
    })),
  };
}

type PatchedRow = {
  rowKey: string;
  cells: { columnCode: string; value: unknown }[];
};
const patched: PatchedRow[] = [];

function mockServer(): void {
  patched.length = 0;

  vi.stubGlobal(
    "fetch",
    vi.fn(async (_path: string, init?: RequestInit) => {
      if (init?.method === "PATCH") {
        patched.push(
          ...(JSON.parse(String(init.body)) as { rows: PatchedRow[] }).rows,
        );

        return new Response(
          JSON.stringify({ appliedCells: 1, rowVersions: {}, validation: [] }),
          {
            status: 200,
            headers: { "Content-Type": "application/json" },
          },
        );
      }

      return new Response(JSON.stringify(sliceFixture()), {
        status: 200,
        headers: { "Content-Type": "application/json" },
      });
    }),
  );
}

/** Page: a paragraph above the grid (Chrome sends `paste` here by text selection) and a button outside the grid. */
async function show(): Promise<{
  stub: HTMLElement;
  paragraph: HTMLElement;
  outsideButton: HTMLElement;
}> {
  const client = new QueryClient({
    defaultOptions: { queries: { retry: false } },
  });

  render(
    <MantineProvider>
      <QueryClientProvider client={client}>
        <p data-testid="page-paragraph">Заголовок документа</p>
        <button type="button">поза-сіткою</button>
        <DocumentGrid
          documentId={1}
          tableInstanceId={1}
          tableDefId={1}
          periodKey={202609}
          readOnly={false}
          allowsDynamicRows={false}
          maxDynamicRows={null}
        />
      </QueryClientProvider>
    </MantineProvider>,
  );

  return {
    stub: await screen.findByTestId("revogrid-stub"),
    paragraph: screen.getByTestId("page-paragraph"),
    outsideButton: screen.getByRole("button", { name: "поза-сіткою" }),
  };
}

/** `paste` into the target as the browser chooses it; returns whether anyone called `preventDefault`. */
function pasteInto(target: Element, text: string): boolean {
  return !fireEvent.paste(target, {
    clipboardData: { getData: () => text, setData: vi.fn() },
  });
}

const values = (): unknown[] =>
  patched.flatMap((row) => row.cells.map((cell) => cell.value));

/** A legitimate paste inside the grid — the control point "the PATCH has already gone". */
async function controlPaste(stub: HTMLElement): Promise<void> {
  pasteInto(stub, "5\n");
  await waitFor(() => expect(values()).toContain("5"));
}

afterEach(() => {
  cancelAutosave();
  resetPending();
  vi.unstubAllGlobals();
  (document.activeElement as HTMLElement | null)?.blur?.();
});

describe("DocumentGrid + bodyPaste: Ctrl+V поза обгорткою сітки (T4-02)", () => {
  it("після фокуса комірки й фокуса на <body> paste в абзац поза сіткою пише у ВИДІЛЕНУ комірку", async () => {
    mockServer();
    const { paragraph } = await show();

    fireEvent.click(screen.getByRole("button", { name: "focus-r3-c2" }));
    // The editor is closed with Esc: focus is on `<body>`, the text selection is in the paragraph.
    expect(document.activeElement).toBe(document.body);

    // ⛔ Mutation proof: without `installBodyPasteRedirect` in `DocumentGrid`
    // (the state before T4-02) only the document sees the event, no PATCH goes — the test is red.
    expect(pasteInto(paragraph, "77\n")).toBe(true);

    await waitFor(() =>
      expect(patched.some((row) => row.rowKey === "r3")).toBe(true),
    );
    const row = patched.find((r) => r.rowKey === "r3");
    expect(row?.cells.map((cell) => [cell.columnCode, cell.value])).toEqual([
      ["C2", "77"],
    ]);
  });

  it("v1-дірка: клік повз сітку (абзац) -> сторонній Ctrl+V НЕ пише в сітку і не ковтає подію", async () => {
    mockServer();
    const { stub, paragraph } = await show();

    fireEvent.click(screen.getByRole("button", { name: "focus-r3-c2" }));
    fireEvent.pointerDown(paragraph);
    fireEvent.mouseDown(paragraph);

    // ⛔ Mutation proof: with `bodyPaste.ts` v1 (`e9028f0c`, no disarming)
    // `defaultPrevented === true` and '77' goes into r3/C2 — the test is red.
    expect(pasteInto(paragraph, "77\n")).toBe(false);

    await controlPaste(stub);
    expect(values()).not.toContain("77");
  });

  it("v1-дірка: Tab на кнопку поза сіткою, потім фокус знову на <body> -> Ctrl+V НЕ пише в сітку", async () => {
    mockServer();
    const { stub, paragraph, outsideButton } = await show();

    fireEvent.click(screen.getByRole("button", { name: "focus-r3-c2" }));
    outsideButton.focus();
    // The button disappeared/lost focus: focus is on `<body>` again, as in the T4-02 case.
    // Protects only disarming on `focusin`, not a check of `activeElement`.
    outsideButton.blur();
    expect(document.activeElement).toBe(document.body);

    // ⛔ Mutation proof: without the `focusin` listener in `bodyPaste.ts` the grid stays
    // armed, and '77' goes into r3/C2 — the test is red.

    expect(pasteInto(paragraph, "77\n")).toBe(false);

    await controlPaste(stub);
    expect(values()).not.toContain("77");
  });

  it("сітку озброєно клавішею, але виділення немає -> НЕ пише в кут (0,0)", async () => {
    mockServer();
    const { stub, paragraph } = await show();

    // Activity in the grid without `focuscell`: `selection.current === null`.
    fireEvent.keyDown(stub, { key: "Shift", code: "ShiftLeft" });

    // ⛔ Mutation proof: `hasSelection` in `DocumentGrid` replaced with
    // `() => true` -> `onPaste` takes `TableCornerAnchor` and '77' lands in r1/C1.
    expect(pasteInto(paragraph, "77\n")).toBe(false);

    await controlPaste(stub);
    expect(values()).not.toContain("77");
  });
});
