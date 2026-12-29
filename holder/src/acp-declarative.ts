import { randomBytes } from "node:crypto";
import { mkdirSync, writeFileSync } from "node:fs";
import { join } from "node:path";
import type { AcpDialect } from "./acp";
import type { AcpLaunchOptions, Launch } from "./record";

/**
 * Builds a declarative `AcpDialect` from `launch.acp` options (no CLI-specific code).
 */
export function declarativeAcp(opts: AcpLaunchOptions): AcpDialect {
  const name = opts.name?.trim() || "ACP agent";
  const loginHint = opts.login_hint?.trim() || "sign in to the agent CLI";
  const adviceRules = (opts.advice ?? [])
    .map((r) => {
      try {
        return { re: new RegExp(r.pattern, "i"), message: r.message };
      } catch {
        return null;
      }
    })
    .filter((r): r is { re: RegExp; message: string } => r !== null);

  const hasSettings =
    opts.apply_settings === true || !!opts.mode_fallbacks || !!opts.effort_aliases || opts.split_effort_suffix === true;

  return {
    name,
    loginHint,
    steers: opts.steers === true,
    resumes: opts.resumes === true,
    authMethod(methods) {
      if (!opts.auth_method) {
        return null;
      }
      if (opts.auth_method === "*") {
        const first = methods.find((m) => !(m as { type?: string }).type || (m as { type?: string }).type !== "terminal");
        return first?.id ?? null;
      }
      const exact = methods.find((m) => m.id === opts.auth_method);
      if (exact) {
        return exact.id;
      }
      const fallback = methods.find((m) => !(m as { type?: string }).type || (m as { type?: string }).type !== "terminal");
      return fallback?.id ?? null;
    },
    settings: hasSettings
      ? (launch: Launch) => ({
          mode: launch.mode,
          modeFallbacks: opts.mode_fallbacks ?? undefined,
          model: launch.model,
          effort: launch.effort,
          names: opts.effort_aliases ?? undefined,
          splitEffortSuffix: opts.split_effort_suffix === true,
        })
      : undefined,
    prompt: opts.prompt_file_threshold && opts.prompt_file_threshold > 0
      ? (text: string, launch: Launch) => {
          if (text.length <= opts.prompt_file_threshold! || !launch.prompt_dir) {
            return text;
          }
          mkdirSync(launch.prompt_dir, { recursive: true });
          const file = join(launch.prompt_dir, `prompt-${randomBytes(6).toString("hex")}.md`);
          writeFileSync(file, text, "utf8");
          return `Read the full instructions from ${file} and follow them.`;
        }
      : undefined,
    advice: adviceRules.length
      ? (error: string) => adviceRules.find((r) => r.re.test(error))?.message ?? null
      : undefined,
  };
}
