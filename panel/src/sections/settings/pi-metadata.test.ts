import { render } from "@testing-library/svelte";
import { describe, expect, test } from "vitest";
import { setLang } from "../../lib/lang.svelte.ts";
import { canTake, effortsOf, isKnown, modelLabel, modelsOf, sessionHint, toolName } from "../project-settings/roles.ts";
import type { ConfigAnswer, RoleTool } from "../project-settings/types.ts";
import ApprovalThresholds from "./ApprovalThresholds.svelte";
import PluginConsent from "./plugins/PluginConsent.svelte";
import { cliText, modelOptions } from "./plugins/agentCli.ts";
import { rightText } from "./plugins/texts.ts";
import type { Tool } from "./types.ts";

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
  test("roles.ts resolves pi models, labels, efforts, hints, and validation from metadata", () => {
    setLang("en");
    const cfg: ConfigAnswer = {
      file: ".aiflow/config.json",
      sections: [],
      claude_models: [],
      efforts: [],
      options: [],
      models: { tools: [PI_ROLE_TOOL] },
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
});
