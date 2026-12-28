// The result of a run of a plugin's agent, as its window shows it.
import { T } from "../../../lib/lang.svelte.ts";

/** GET /api/agent_result?project=&id= */
export interface RunAnswer {
  /** The state of the task. */
  state: string;
  format: "json" | "markdown" | "text";
  /** Only of a finished run: before that a check can still refuse it. */
  result: string | null;
  /** The current attempt, or the last one; 0: not begun. A retry of the user starts from 1 again. */
  attempt: number;
  attempts: number;
  /** The last attempt that failed. */
  refusal: { at: string; kind: "format" | "check" | "silent" | (string & {}); reason: string } | null;
}

/** More Markdown than this makes the page slow. */
export const MAX_MARKDOWN = 200_000;

/** Every token stays as it is: a number that JavaScript cannot hold keeps its digits. */
export function indentJson(text: string): string {
  let out = "";
  let depth = 0;
  let before = "";
  const line = () => "\n" + "  ".repeat(depth);
  for (const [token] of text.matchAll(/"[^"\\]*(?:\\.[^"\\]*)*"|[{}[\],:]|[^\s{}[\],:"]+/g)) {
    const opened = before === "{" || before === "[";
    if (token === "}" || token === "]") {
      depth--;
      out += opened ? token : line() + token;
    } else {
      if (opened) out += line();
      out += token === ":" ? ": " : token;
      if (token === ",") out += line();
      if (token === "{" || token === "[") depth++;
    }
    before = token;
  }
  return out;
}

/** Why there is no result. */
export function noResult({ state }: RunAnswer): string {
  switch (state) {
    case "done": return T("Файл результата не найден.", "The file of the result is not there.");
    case "cancelled": return T("Задача снята: результата нет.", "The task is cancelled: there is no result.");
    case "needs_human": return T("Агент остановлен: результата нет.", "The agent is stopped: there is no result.");
    case "agent_checking": return T("Плагин проверяет работу. Результат появится здесь после проверки.", "The plugin checks the work. The result appears here after the check.");
    default: return T("Результата ещё нет: он появится здесь, когда агент закончит.", "There is no result yet: it appears here when the agent ends.");
  }
}

/** After "Last refusal:". */
export function refusalText(kind: string): string {
  switch (kind) {
    case "format": return T("результат не прошёл проверку формата", "the result did not pass the check of its format");
    case "check": return T("плагин не принял результат", "the plugin did not accept the result");
    case "silent": return T("агент не дал результата", "the agent gave no result");
    default: return T("попытка не удалась", "the attempt failed");
  }
}
