import { fireEvent, screen, within } from "@testing-library/svelte";
import { expect, test } from "vitest";
import { json, type Routes } from "../../fixtures/index.ts";
import { resizeTo } from "../../fixtures/phone.ts";
import { nodes, pairings } from "../../fixtures/server.ts";
import { button, field, nextState, openSection, press, settle, testPage, type } from "../../fixtures/testing.ts";
import { toasts } from "../../kit/toast.svelte.ts";
import { setLang } from "../../lib/lang.svelte.ts";
import { NodesPage } from "./index.ts";

testPage();
const open = (routes: Routes = {}) => openSection(NodesPage, { "GET /api/nodes": nodes, ...routes }, { mode: "server", tab: "nodes" });
const row = (name: string) => screen.getByRole("row", { name: new RegExp(name) });
const actions = (name: string) => within(row(name)).queryAllByRole("button").map((one) => one.textContent);

test("the rows show the status, and a node without a name shows its id", async () => {
  await open();
  expect(actions("n3")).toEqual(["Revoke", "Rename"]);
  expect(row("n3").textContent).toContain("connect again");
  expect(actions("office")).toEqual(["Revoke", "Rename"]);
  expect(row("office").textContent).toContain("online");
  expect(screen.queryByRole("button", { name: "Approve" })).toBeNull();
  expect(row("laptop").textContent).toContain("last seen");
  expect(screen.getByRole("columnheader", { name: "Client version" })).toBeTruthy();
});

const dialog = () => screen.queryByRole("dialog");
const connect = () => press("Connect a computer");

test("a new code is shown with the address, and the time that is left goes down", async () => {
  await open(pairings());
  await connect();
  expect(dialog()!.textContent).toContain("https://aiflow.example.com");
  expect(dialog()!.textContent).toContain("7KQ2-M9XD-4TRB-W3HE");
  expect(dialog()!.textContent).toContain("10:00");
  await settle(61_000);
  expect(dialog()!.textContent).toContain("8:59");
});

test.each([["behind", 8], ["ahead of", -8]])("the countdown starts at once when the clock of this computer is %s the clock of the server", async (_, seconds) => {
  const made = { id: "p1", code: "A", origin: "https://aiflow.example.com", expires_at: new Date(Date.now() + (600 + seconds) * 1000).toISOString() };
  await open({ ...pairings(), "POST /api/nodes/pairings": () => made });
  await connect();
  expect(dialog()!.textContent).toContain("10:00");
  await settle(2_000);
  expect(dialog()!.textContent).toContain("9:58");
});

test("the window asks every 2 s; when the code is used it closes, names the computer, and the lists load again", async () => {
  const list = nodes();
  let states = 0;
  let asked = 0;
  let used = false;
  const panel = await open({
    ...pairings(),
    "GET /api/nodes": () => list,
    "GET /api/nodes/pairings/*": () => { asked++; return used ? { status: "used", node: list.nodes[0] } : { status: "waiting" }; },
  });
  panel.store.subscribe(() => states++);
  await connect();
  await settle(4_000);
  expect(asked).toBe(2);
  list.nodes = [{ ...list.nodes[0]!, name: "new-laptop" }];
  used = true;
  await settle(2_000);
  expect(dialog()).toBeNull();
  expect(toasts.text).toBe("Computer new-laptop is connected");
  expect(row("new-laptop")).toBeTruthy();
  states = 0;
  await settle(300);
  expect(states).toBe(1);
  await settle(10_000);
  expect(asked).toBe(3);
});

test("a closed window asks no more, and its late answer changes nothing", async () => {
  let answer: (made: unknown) => void = () => undefined;
  let asked = 0;
  await open({ ...pairings(), "POST /api/nodes/pairings": () => new Promise((resolve) => (answer = resolve as typeof answer)), "GET /api/nodes/pairings/*": () => { asked++; return { status: "used" }; } });
  await connect();
  expect(dialog()!.textContent).toContain("Making a code");
  await fireEvent.keyDown(dialog()!, { key: "Escape" });
  await settle();
  expect(dialog()).toBeNull();
  answer({ id: "p1", code: "A", origin: "https://aiflow.example.com", expires_at: new Date(Date.now() + 60_000).toISOString() });
  await settle(10_000);
  expect(asked).toBe(0);
  expect(dialog()).toBeNull();
});

test("an expired code goes away, and a new one can be made; a lost question is asked again", async () => {
  let made = 0;
  let asked = 0;
  await open({
    ...pairings(),
    "POST /api/nodes/pairings": () => ({ id: `p${++made}`, code: `CODE-${made}`, origin: "https://aiflow.example.com", expires_at: new Date(Date.now() + 600_000).toISOString() }),
    "GET /api/nodes/pairings/*": ({ url }) => (++asked === 1 ? json({ error: "bad gateway" }, 502) : { status: url.endsWith("/p1") ? "expired" : "waiting" }),
  });
  await connect();
  await settle(2_000);
  expect(dialog()!.textContent).toContain("CODE-1");
  await settle(2_000);
  expect(dialog()!.textContent).toContain("no longer valid");
  expect(dialog()!.textContent).not.toContain("CODE-1");
  await press("New code");
  await settle(2_000);
  expect(dialog()!.textContent).toContain("CODE-2");
});

test("a refused code says why and can be asked for again", async () => {
  let works = false;
  const make = pairings();
  await open({ ...make, "POST /api/nodes/pairings": (request) => (works ? make["POST /api/nodes/pairings"]!(request) : json({ error: "not_configured", message: "Aiflow:PublicOrigin is not set on the server." }, 503)) });
  await connect();
  expect(within(dialog()!).getByRole("alert").textContent).toContain("PublicOrigin is not set");
  works = true;
  await press("New code");
  expect(dialog()!.textContent).toContain("7KQ2-M9XD-4TRB-W3HE");
});

test("a node is revoked only after the question, and then it leaves the list", async () => {
  let revoked = 0;
  const list = nodes();
  await open({
    "GET /api/nodes": () => list,
    "POST /api/nodes/n1/revoke": () => { revoked++; list.nodes = list.nodes.filter(({ id }) => id !== "n1"); return {}; },
  });
  await press("Revoke", row("office"));
  await press("Keep it");
  expect(revoked).toBe(0);
  await press("Revoke", row("office"));
  expect(screen.getByRole("dialog").textContent).toContain("Revoke node office?");
  await press("Revoke", screen.getByRole("dialog"));
  expect(revoked).toBe(1);
  expect(screen.queryByRole("dialog")).toBeNull();
  await settle();
  expect(screen.queryByRole("row", { name: /office/ })).toBeNull();
  expect(row("laptop")).toBeTruthy();
});

test("a name that is being edited survives a new list, a snapshot and another language", async () => {
  const sent: unknown[] = [];
  const panel = await open({ "POST /api/nodes/n1/rename": ({ body }) => { sent.push(body); return {}; } });
  await press("Rename", row("office"));
  const input = field("Node name");
  expect(document.activeElement).toBe(input);
  await type(input, "  main office ");
  await nextState(panel);
  panel.ui.tab = "tasks";
  await settle();
  panel.ui.tab = "nodes";
  setLang("ru");
  await settle();
  expect(field("Имя ноды")).toBe(input);
  expect(input.value).toBe("  main office ");
  setLang("en");
  await fireEvent.keyDown(input, { key: "Enter" });
  await settle();
  expect(sent).toEqual([{ name: "main office" }]);
  expect(screen.queryByLabelText("Node name")).toBeNull();
});

test("an empty name is refused, a failed save keeps the text, Escape gives up", async () => {
  await open({ "POST /api/nodes/n1/rename": () => json({ error: "the name is taken" }, 409) });
  await press("Rename", row("office"));
  await type(field("Node name"), "  ");
  await press("Save");
  expect(toasts.text).toBe("A node name is 1 to 64 characters");
  await type(field("Node name"), "laptop");
  await press("Save");
  expect(toasts.text).toBe("Failed: the name is taken");
  expect(field("Node name").value).toBe("laptop");
  await fireEvent.keyDown(field("Node name"), { key: "Escape" });
  expect(button("Rename", row("office"))).toBeTruthy();
});

test("on a phone a card has all that the row has, with the same actions; a typed name survives the turn of the phone", async () => {
  resizeTo(360);
  const sent: unknown[] = [];
  let revoked = 0;
  await open({ "POST /api/nodes/n1/rename": ({ body }) => { sent.push(body); return {}; }, "POST /api/nodes/n1/revoke": () => { revoked++; return {}; } });
  const card = () => [...document.querySelectorAll<HTMLElement>("article, .card")].find((one) => one.textContent!.includes(node.fingerprint))!;
  const node = nodes().nodes.find(({ id }) => id === "n1")!;
  for (const text of [node.name!, node.fingerprint, node.plugin_version!, "online"]) expect(card().textContent).toContain(text);
  await press("Rename", card());
  await type(field("Node name"), "desk");
  resizeTo(1200);
  await settle();
  expect(within(screen.getByRole("table")).getByLabelText<HTMLInputElement>("Node name").value).toBe("desk");
  resizeTo(360);
  await settle();
  await press("Save");
  expect(sent).toEqual([{ name: "desk" }]);
  await press("Revoke", card());
  await press("Revoke", screen.getByRole("dialog"));
  expect(revoked).toBe(1);
});

test("an error can be retried, and then no nodes yet", async () => {
  let works = false;
  await open({ "GET /api/nodes": () => (works ? { nodes: [] } : json({ error: "the database is locked" }, 500)) });
  expect(screen.getByRole("alert").textContent).toContain("the database is locked");
  works = true;
  await press("Retry");
  expect(screen.queryByRole("alert")).toBeNull();
  expect(screen.getByText("No nodes yet")).toBeTruthy();
});

test("the list loads each time the tab opens", async () => {
  let asked = 0;
  const { ui } = await open({ "GET /api/nodes": () => { asked++; return nodes(); } });
  ui.tab = "tasks";
  await settle(120_000);
  expect(asked).toBe(1);
  ui.tab = "nodes";
  await settle();
  expect(asked).toBe(2);
});
