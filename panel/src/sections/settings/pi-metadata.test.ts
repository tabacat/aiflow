import { fireEvent, render, screen } from "@testing-library/svelte";
import { describe, expect, test } from "vitest";
import { settingsRoutes } from "../../fixtures/settings.ts";
import { openSection, settle, testPage } from "../../fixtures/testing.ts";
import { setLang } from "../../lib/lang.svelte.ts";
import type { LimitProvider } from "../../lib/types.ts";
import ModelWindow from "../console/chat/ModelWindow.svelte";
import { openProjectSettings, ProjectSettingsWindow } from "../project-settings/index.ts";
import { canTake, effortsOf, isKnown, modelLabel, modelsOf, sessionHint, toolName } from "../project-settings/roles.ts";
import type { ConfigAnswer, RoleTool } from "../project-settings/types.ts";
import ApprovalThresholds from "./ApprovalThresholds.svelte";
import LimitsSettings from "./LimitsSettings.svelte";
import PluginConsent from "./plugins/PluginConsent.svelte";
import { cliText, modelOptions } from "./plugins/agentCli.ts";
import { rightText } from "./plugins/texts.ts";
import SettingsPage from "./SettingsPage.svelte";
import SettingsWindows from "./SettingsWindows.svelte";
import type { Tool } from "./types.ts";

testPage();

const PI_ROLE_TOOL: RoleTool = {
  id: "pi",
  name: "Pi Agent",
  state: "ok",
  why: "",
  models: ["pi/fast", "pi/deep"],
  session: true,
  reviews: true,
  efforts: ["low", "high"],
  model_format: "provider/model",
  models_fixed: false,
  model_labels: { "pi/fast": "Pi Fast" },
  session_hint: "Pi runs via plugin adapter.",
  plugin_id: "cli-pi",
  plugin_installed: true,
};

const PI_TOOL: Tool = {
  ...PI_ROLE_TOOL,
  abbr: "PI",
  custom: false,
  enabled: true,
  used_by: [],
  harnesses: [{ id: "pi", name: "Pi Agent", plugin_install: true, plugin_update: true, mcp_install: true }],
};

describe("metadata-driven panel with arbitrary CLI ID (pi)", () => {
  test("roles.ts resolves pi models, labels, efforts, hints, and does not leak opencode models", () => {
    setLang("en");
    const cfg: ConfigAnswer = {
      file: ".aiflow/config.json",
      sections: [],
      claude_models: [],
      efforts: [],
      options: [],
      models: { opencode: ["opencode-go/leak"], tools: [PI_ROLE_TOOL] },
    };

    expect(toolName(cfg, "pi")).toBe("Pi Agent");
    expect(modelsOf(cfg, "pi")).toEqual([
      { value: "pi/fast", label: "Pi Fast", group: "pi" },
      { value: "pi/deep", label: "pi/deep", group: "pi" },
    ]);
    expect(effortsOf(cfg, "pi")).toEqual(["low", "high"]);
    expect(modelLabel(cfg, "pi", "pi/fast")).toBe("Pi Fast");
    expect(modelLabel(cfg, "pi", "")).toBe("Pi Agent default");
    expect(isKnown(cfg, "pi", "pi/fast")).toBe(true);
    expect(isKnown(cfg, "pi", "pi/unknown")).toBe(false);
    const take = canTake(PI_ROLE_TOOL);
    expect(typeof take === "function" && take("pi/custom")).toBe(true);
    expect(typeof take === "function" && take("bare-alias")).toBe(false);
    expect(sessionHint(PI_ROLE_TOOL)).toBe("Pi runs via plugin adapter.");

    // Plugin CLI with empty models does NOT inherit opencode's models
    const emptyPiCfg: ConfigAnswer = {
      ...cfg,
      models: { opencode: ["opencode-go/leak"], tools: [{ ...PI_ROLE_TOOL, models: [] }] },
    };
    expect(modelsOf(emptyPiCfg, "pi")).toEqual([]);
  });

  test("agentCli.ts formats pi labels and groups provider/model options from metadata", () => {
    setLang("en");
    expect(cliText([PI_TOOL], { cli: "pi", model: "pi/fast", effort: "high" })).toBe("Pi Agent · Pi Fast · high");
    const opts = modelOptions(PI_TOOL, "pi/fast");
    expect(opts[1]).toEqual({ value: "pi/fast", label: "Pi Fast", group: "pi" });
  });

  test("ApprovalThresholds renders dynamic pi provider and windows", () => {
    setLang("en");
    const { getByRole, getByText } = render(ApprovalThresholds, {
      values: { pi: { day: 75 } },
      providers: [{ id: "pi", name: "Pi Cloud", windows: [{ id: "day", label: "day" }] }],
      save: () => {},
    });
    expect(getByRole("group", { name: "Permission threshold: Pi Cloud" })).toBeTruthy();
    expect(getByText("day")).toBeTruthy();
  });

  test("PluginConsent displays cli right and capabilities for a CLI plugin", () => {
    setLang("en");
    expect(rightText("cli")).toBe("provide a CLI agent integration");
    const { getByText } = render(PluginConsent, {
      plugin: {
        ask: true,
        token: "tok-pi",
        id: "cli-pi",
        name: "Pi CLI",
        version: "1.0.0",
        source: "github:tabacat/claude-plugins@app-plugins",
        rights: ["cli"],
        touches: ["processes"],
        cli: {
          id: "pi",
          name: "Pi Agent",
          capabilities: {
            session: true,
            reviews: true,
            review_mode: "holder",
            steers_mid_turn: true,
            compact: true,
            rewind: false,
            resumes_crashed: true,
          },
        },
      },
      onclose: () => {},
      onagree: () => {},
    });
    expect(getByText("CLI integration")).toBeTruthy();
    expect(getByText("Pi Agent")).toBeTruthy();
  });

  test("ToolRow upgrade_prompt surfaces one-click PluginConsent install for missing CLI plugin", async () => {
    setLang("en");
    const sent: Record<string, unknown>[] = [];
    const missingPi: Tool = {
      id: "pi",
      name: "pi",
      abbr: "PI",
      custom: false,
      enabled: false,
      state: "missing",
      why: "plugin not installed",
      upgrade_prompt: true,
      plugin_installed: false,
      catalog_plugin: { id: "cli-pi", source: "github:tabacat/claude-plugins@app-plugins" },
      models: [],
      session: false,
      used_by: [{ project: "demo", role: "worker" }],
    };
    await openSection(SettingsPage, settingsRoutes({
      get_tools: () => ({ ok: true, setup_done: true, tools: [missingPi], installable_plugins: [] }),
      prepare_app_plugin: () => ({
        package: {
          ask: true,
          token: "tok-pi",
          id: "cli-pi",
          name: "Pi CLI",
          version: "1.0.0",
          source: "github:tabacat/claude-plugins@app-plugins",
          rights: ["cli"],
          touches: ["processes"],
        },
      }),
      install_app_plugin: () => ({ ok: true }),
    }, sent), { tab: "settings" });
    await settle();

    const installBtn = screen.getByRole("button", { name: "Install plugin" });
    await fireEvent.click(installBtn);
    await settle();
    expect(screen.getByText("Install Pi CLI 1.0.0?")).toBeTruthy();
    expect(sent.some((a) => a.action === "prepare_app_plugin" && a.id === "cli-pi")).toBe(true);
  });

  test("Wizard renders pi when found and installable CLI plugins when none found", async () => {
    setLang("en");
    await openSection(SettingsWindows, settingsRoutes({
      get_tools: () => ({
        ok: true,
        setup_done: false,
        tools: [],
        installable_plugins: [{ id: "cli-pi", name: "Pi CLI", description: "Pi agent", version: "1.0.0", source: "github:tabacat/claude-plugins@app-plugins" }],
      }),
    }), {});
    await settle();
    expect(screen.getByText("Pi CLI")).toBeTruthy();
    expect(screen.getByRole("button", { name: "Install plugin" })).toBeTruthy();
  });

  test("LimitsSettings renders dynamic pi provider with localized source_label", async () => {
    setLang("en");
    const piProvider: LimitProvider = {
      id: "pi",
      name: "Pi Cloud",
      plan: "Pro",
      source: "plugin:cli-pi",
      source_label: "from Pi Cloud API",
      status: "ok",
      reason: null,
      note: null,
      fetched_at: "2026-12-29T10:00:00Z",
      state: "ok",
      windows: [],
    };
    await openSection(LimitsSettings, settingsRoutes(), {
      state: () => ({ version: "1.0.0", projects: [], limits: { warn_percent: 90, providers: [piProvider] } } as never),
    });
    await settle();
    expect(screen.getByText("Pi Cloud")).toBeTruthy();
    expect(screen.getByText(/from Pi Cloud API/)).toBeTruthy();
  });

  test("RoleField renders pi tool, model labels, efforts, and session hint in project settings", async () => {
    setLang("en");
    const panel = await openSection(ProjectSettingsWindow, settingsRoutes({
      get_project_config: () => ({
        file: ".aiflow/config.json",
        sections: [{
          id: "models",
          title: "Models",
          intro: "",
          fields: [{
            label: "Worker",
            hint: "",
            kind: "role",
            controls: [
              { key: "worker_tool", kind: "tool", session: true },
              { key: "worker_model", kind: "model", tool_key: "worker_tool" },
              { key: "worker_effort", kind: "effort", tool_key: "worker_tool" },
            ],
          }],
        }],
        claude_models: [],
        efforts: [],
        models: { tools: [PI_ROLE_TOOL] },
        options: [
          { key: "worker_tool", value: "pi", default: "pi", is_set: true },
          { key: "worker_model", value: "pi/fast", default: null, is_set: true },
          { key: "worker_effort", value: "high", default: null, is_set: true },
        ],
      }),
    }), {});
    openProjectSettings(panel, "shop-api");
    await settle();
    expect(screen.getAllByText("Pi Agent").length).toBeGreaterThan(0);
    expect(screen.getByText("Pi runs via plugin adapter.")).toBeTruthy();
  });

  test("ModelWindow uses modelFormat metadata for pi models", () => {
    setLang("en");
    const { getByText } = render(ModelWindow, {
      tools: [{ value: "pi", label: "Pi Agent" }],
      tool: "pi",
      picked: "pi",
      model: "pi/fast",
      effort: "high",
      models: [{ value: "pi/fast", label: "Pi Fast" }],
      modelFormat: "provider/model",
      efforts: ["low", "high"],
      tokens: 12_000,
      onpick: () => {},
      onapply: () => {},
      onretry: () => {},
      onclose: () => {},
    });
    expect(getByText("Pi Fast")).toBeTruthy();
  });
});
