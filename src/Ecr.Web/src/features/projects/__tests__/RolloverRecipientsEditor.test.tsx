import { afterEach, describe, expect, it, vi } from "vitest";
import {
  fireEvent,
  render,
  screen,
  waitFor,
  within,
} from "@testing-library/react";
import { MantineProvider } from "@mantine/core";
import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { RolloverRecipientsEditor } from "@/features/projects/rollover/RolloverRecipientsEditor";
import { testTheme } from "@/test/render";

/**
 * ✎ project-window (етап 6, §9 п.1, п.7): редактор отримувачів сповіщень переходу року. Перелік і чинні отримувачі —
 * із сервера; канали й видалення змінюють чернетку; «Зберегти» шле перелік ЦІЛКОМ (`PUT`) на адресу проєкту або
 * системних типових; без `Security.ManageUsers` і `Project.Manage` — лише ролі (уже додані користувачі лишаються в переліку
 * і в тілі); ✎ 15.12: з одним `Project.Manage` пошук є, але без адрес (сервер їх не віддає).
 *
 * Мутації (локально): у `saveRolloverRecipients` завжди адреса проєкту — червоний тест системних; не повертати рядки
 * користувачів у тілі — червоний тест збереження.
 */

interface Sent {
  readonly method: string;
  readonly path: string;
  readonly body: unknown;
}

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), {
    status,
    headers: { "Content-Type": "application/json" },
  });

const ProjectView = {
  projectId: 7,
  recipients: [
    {
      userId: 11,
      roleId: null,
      name: "Aigerim S.",
      email: true,
      myTasks: false,
      isActive: true,
      hasEmail: false,
    },
    {
      userId: null,
      roleId: 3,
      name: "ECOLOGIST",
      email: true,
      myTasks: true,
      isActive: true,
      hasEmail: null,
    },
  ],
  effectiveSource: "Project",
  effective: [
    {
      userId: 11,
      displayName: "Aigerim S.",
      email: true,
      myTasks: true,
      hasEmail: false,
    },
  ],
  mailConfigured: false,
};

function serve(
  permissions: string[],
  view: unknown = ProjectView,
  searchEmail: string | null = "b.n@example.test",
  others = 0,
): Sent[] {
  const sent: Sent[] = [];
  vi.stubGlobal(
    "fetch",
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const path = String(input).split("?")[0] ?? "";
      const method = init?.method ?? "GET";
      if (method !== "GET")
        sent.push({
          method,
          path,
          body: JSON.parse(String(init?.body)) as unknown,
        });

      if (path.endsWith("/api/v1/me")) return json({ permissions });
      if (path.endsWith("/api/v1/roles/approvers")) {
        return json([
          {
            id: 3,
            code: "ECOLOGIST",
            nameL10n: null,
            isBuiltIn: false,
            isGeneralApprover: false,
          },
          {
            id: 4,
            code: "AUDITOR",
            nameL10n: null,
            isBuiltIn: false,
            isGeneralApprover: false,
          },
        ]);
      }
      if (path.endsWith("/api/v1/users/search")) {
        return json([
          {
            id: 12,
            userName: "b.n",
            displayName: "Bolat N.",
            email: searchEmail,
            isActive: true,
          },
          ...Array.from({ length: others }, (_, n) => ({
            id: 100 + n,
            userName: `u${String(n)}`,
            displayName: `Bolat ${String(n)}`,
            email: null,
            isActive: true,
          })),
        ]);
      }
      if (path.endsWith("rollover/recipients")) {
        return json(
          method === "PUT" ? { ...(view as object), recipients: [] } : view,
        );
      }
      return json(null);
    }),
  );
  return sent;
}

function show(projectId?: number): void {
  render(
    <MantineProvider theme={testTheme}>
      <QueryClientProvider
        client={
          new QueryClient({ defaultOptions: { queries: { retry: false } } })
        }
      >
        <RolloverRecipientsEditor projectId={projectId} />
      </QueryClientProvider>
    </MantineProvider>,
  );
}

const row = (key: string): HTMLElement =>
  document.querySelector(`[data-rollover-recipient="${key}"]`) as HTMLElement;

afterEach(() => vi.unstubAllGlobals());

describe("RolloverRecipientsEditor", () => {
  it("показує перелік, попередження «пошту не налаштовано», «без адреси» і хто отримає зараз", async () => {
    serve(["Document.View"]);
    show(7);

    await waitFor(() => expect(row("u11")).not.toBeNull());
    expect(row("r3").textContent).toContain("ECOLOGIST");
    expect(row("u11").querySelector("[data-rollover-no-email]")).not.toBeNull();
    expect(
      document.querySelector('[data-rollover-mail="not-configured"]'),
    ).not.toBeNull();
    expect(
      document.querySelector('[data-rollover-effective="Project"]')
        ?.textContent,
    ).toContain("Aigerim S.");
    // Без Security.ManageUsers і Project.Manage — пошуку користувачів немає, ролі є.
    await waitFor(() =>
      expect(
        document.querySelector('[data-rollover-users="unavailable"]'),
      ).not.toBeNull(),
    );
    expect(
      screen.getByRole("button", { name: /projectRollover\.recipients\.save/ }),
    ).toHaveProperty("disabled", true);
  });

  it("канал і видалення змінюють чернетку; «Зберегти» шле перелік цілком на адресу проєкту", async () => {
    const sent = serve(["Project.Manage"]);
    show(7);
    await waitFor(() => expect(row("u11")).not.toBeNull());

    // Користувач: увімкнути «Мої завдання». Роль: прибрати.
    fireEvent.click(
      within(row("u11")).getAllByRole("checkbox")[1] as HTMLElement,
    );
    fireEvent.click(within(row("r3")).getByRole("button"));
    expect(row("r3")).toBeNull();

    fireEvent.click(
      screen.getByRole("button", { name: /projectRollover\.recipients\.save/ }),
    );

    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]?.method).toBe("PUT");
    expect(sent[0]?.path).toMatch(
      /\/api\/v1\/projects\/7\/rollover\/recipients$/,
    );
    expect(sent[0]?.body).toEqual({
      recipients: [{ userId: 11, email: true, myTasks: true }],
    });
  });

  it("лише Project.Manage: пошук користувачів є, адреси не показуються, «без адреси» не вигадується", async () => {
    const sent = serve(["Project.Manage"], ProjectView, null);
    show(7);
    await waitFor(() => expect(row("u11")).not.toBeNull());
    expect(
      document.querySelector('[data-rollover-users="unavailable"]'),
    ).toBeNull();

    const search = await screen.findByRole("textbox", {
      name: /projectRollover\.recipients\.addUser/,
    });
    fireEvent.change(search, { target: { value: "Bol" } });
    const option = await screen.findByRole("option", { name: /Bolat N\./ });
    expect(option.textContent).toBe("Bolat N.");
    fireEvent.click(option);
    await waitFor(() => expect(row("u12")).not.toBeNull());
    expect(row("u12").querySelector("[data-rollover-no-email]")).toBeNull();

    fireEvent.click(
      screen.getByRole("button", { name: /projectRollover\.recipients\.save/ }),
    );
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]?.body).toEqual({
      recipients: [
        { userId: 11, email: true, myTasks: false },
        { roleId: 3, email: true, myTasks: true },
        { userId: 12, email: true, myTasks: true },
      ],
    });
  });

  it("more people fit the search than are shown: the last item says so and cannot be added", async () => {
    serve(["Project.Manage"], ProjectView, null, 20);
    show(7);
    await waitFor(() => expect(row("u11")).not.toBeNull());

    fireEvent.change(
      await screen.findByRole("textbox", {
        name: /projectRollover\.recipients\.addUser/,
      }),
      { target: { value: "Bol" } },
    );
    await screen.findByRole("option", { name: "Bolat N." });
    const options = screen.getAllByRole("option");
    expect(options).toHaveLength(21);
    expect(options.at(-1)?.textContent).toContain(
      "common.shownSoFar (shown=20)",
    );
    expect(screen.queryByRole("option", { name: "Bolat 19" })).toBeNull();
  });

  it("системні типові: без «хто отримає зараз», збереження — на адресу системних", async () => {
    const sent = serve(["Project.Manage", "Security.ManageUsers"], {
      ...ProjectView,
      projectId: null,
      recipients: [],
      effectiveSource: null,
      effective: [],
      mailConfigured: true,
    });
    show();

    await waitFor(() =>
      expect(
        document.querySelector('[data-rollover-recipients="empty"]'),
      ).not.toBeNull(),
    );
    expect(document.querySelector("[data-rollover-effective]")).toBeNull();
    expect(document.querySelector("[data-rollover-mail]")).toBeNull();

    // Пошук користувача (право є) і додавання.
    const search = await screen.findByRole("textbox", {
      name: /projectRollover\.recipients\.addUser/,
    });
    fireEvent.change(search, { target: { value: "Bol" } });
    fireEvent.click(await screen.findByRole("option", { name: /Bolat N\./ }));
    await waitFor(() => expect(row("u12")).not.toBeNull());

    fireEvent.click(
      screen.getByRole("button", { name: /projectRollover\.recipients\.save/ }),
    );
    await waitFor(() => expect(sent).toHaveLength(1));
    expect(sent[0]?.path).toMatch(
      /\/api\/v1\/settings\/project-rollover\/recipients$/,
    );
    expect(sent[0]?.body).toEqual({
      recipients: [{ userId: 12, email: true, myTasks: true }],
    });
  });
});
