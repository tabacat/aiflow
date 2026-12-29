import type { ActionResult } from "../../../lib/types.ts";
import type { CliChoice } from "./agentCli.ts";

/** `get_app_plugins` and every action that changes the list. */
export interface PluginsAnswer extends ActionResult {
  plugins: AppPlugin[];
  offered: OfferedPlugin[];
  sources: PluginSource[];
}

/** A plugin of the app: a DLL that runs in a process of its own. Not the aiflow plugin of an agent CLI (`Tool.plugin`). */
export interface AppPlugin {
  id: string;
  name: string;
  description: string;
  version: string;
  /** The address of its source as the user gave it. */
  source: string;
  enabled: boolean;
  state: "running" | "starting" | "off" | "failed" | "incompatible" | "consent";
  /** Why it does not run: for `failed` and `incompatible`, and for `starting` after a failure. */
  error?: string;
  rights: string[];
  /** How many unfinished tasks and runs of agents it can have at the same time. Only with a right that queues them. */
  task_limit?: number;
  tools?: PluginTool[];
  agents?: PluginAgent[];
  checks?: PluginCheck[];
  cli?: PluginCliMeta;
  /** A newer version in the source that this aiflow can run. */
  latest?: string;
}

export interface PluginCliMeta {
  id: string;
  name: string;
  capabilities: {
    session: boolean;
    reviews: boolean;
    review_mode: string;
    steers_mid_turn: boolean;
    compact: boolean;
    rewind: boolean;
    resumes_crashed: boolean;
  };
}

/** A tool that a plugin gives to agents. */
export interface PluginTool {
  name: string;
  description: string;
  access: "read" | "write";
  /** Agents of other plugins may use it too. */
  shared: boolean;
}

/** An agent that a plugin starts by itself. */
export interface PluginAgent {
  name: string;
  title: string;
  description: string;
  access: "read" | "write";
  /** Other plugins may start it. */
  shared: boolean;
  /** `<plugin>/<tool>` of other plugins. */
  foreign_tools: string[];
  /** What the user has not accepted yet. Only for an update. */
  added?: { access: boolean; foreign_tools: string[] };
  /** What the plugin lets it run on, in the order of its choice. Only of an installed plugin. */
  runs_on?: CliChoice[];
  /** The choice of the user in its place. */
  chosen?: CliChoice;
}

/** A check of the work of an agent, before or after it. */
export interface PluginCheck {
  name: string;
  description: string;
}

/** A plugin of a source that is not installed. */
export interface OfferedPlugin {
  id: string;
  name: string;
  description: string;
  version: string;
  source: string;
  /** Why this aiflow cannot run any version of it. */
  incompatible?: string;
}

export interface PluginSource {
  address: string;
  kind: "github" | "url" | "folder";
  count: number;
  /** Its first reading takes long: the next answer has more. */
  reading?: boolean;
  error?: string;
  /** The entries of its catalog that this aiflow cannot read, with the reason. */
  skipped?: string[];
}

/** A downloaded and checked package. */
export interface PluginPackage {
  /** The user has to see it first: an install, a new right or more for an agent. */
  ask: boolean;
  /** Names exactly this package in the install. */
  token: string;
  id: string;
  name: string;
  version: string;
  source: string;
  rights: string[];
  /** Those of `rights` that let the plugin decide in place of the user: they get a warning and a consent of their own. */
  critical?: string[];
  /** The rights that the installed version does not have. Only for an update. */
  added?: string[];
  tools?: PluginTool[];
  agents?: PluginAgent[];
  checks?: PluginCheck[];
  cli?: PluginCliMeta;
  /** What its code reaches by itself, without the API of aiflow. */
  touches: ("network" | "files" | "processes" | "native")[];
  /** The installed version. Only for an update. */
  from?: string;
}
