<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import { T } from "../../../lib/lang.svelte.ts";
  import RunResult from "../dialogs/RunResult.svelte";
  import type { RunAnswer } from "../model/result.ts";

  const done: RunAnswer = { state: "done", format: "markdown", result: "", attempt: 1, attempts: 3, refusal: null };
  const refusal = {
    at: "2026-12-27T10:12:00Z", kind: "check",
    reason: T("В описании нет ссылок на источники.\nДобавьте хотя бы одну ссылку к каждой идее.", "The description has no links to its sources.\nAdd at least one link to each idea."),
  };
  const report = T(
    "# Порядок идей\n\nПрочитано **12** новых идей, три стоит взять первыми.\n\n| Идея | Польза | Работа |\n| --- | --- | ---: |\n| Быстрый поиск | высокая | 2 дня |\n| Выгрузка в CSV | средняя | 1 день |\n| Тёмная тема | средняя | 3 дня |\n\n## Почему так\n\n- Поиск просят чаще всего: [обсуждение](https://example.com/ideas/7).\n- Выгрузка почти готова: осталась команда `export --csv`.\n\n<b>Разметка HTML остаётся текстом</b>, и [такая ссылка](javascript:alert(1)) тоже.\n",
    "# The order of ideas\n\nRead **12** new ideas, three should come first.\n\n| Idea | Value | Work |\n| --- | --- | ---: |\n| Fast search | high | 2 days |\n| Export to CSV | medium | 1 day |\n| Dark theme | medium | 3 days |\n\n## Why\n\n- The search is asked for most: [discussion](https://example.com/ideas/7).\n- The export is nearly ready: only `export --csv` is left.\n\n<b>HTML stays text</b>, and so does [such a link](javascript:alert(1)).\n");
  const json = `{"ideas":[{"id":12345678901234567890,"title":"Fast search","tags":["search","speed"],"notes":[]},{"id":8,"title":"Export: \\"CSV\\"","tags":[],"weight":0.10}],"next":null}`;

  const { Story } = defineMeta({
    title: "Board/Run result",
    component: RunResult,
    parameters: { layout: "fullscreen" },
    args: { title: T("Разобрать новые идеи", "Sort the new ideas"), run: done, onclose: () => undefined },
  });
</script>

<Story name="Markdown" args={{ run: { ...done, result: report } }} />
<Story name="Markdown after a refusal" args={{ run: { ...done, result: report, attempt: 2, refusal } }} />
<Story name="JSON" args={{ run: { ...done, format: "json", result: json } }} />
<Story name="Text" args={{ run: { ...done, format: "text", result: "# not a heading\n<script>alert(1)<\/script>\n\n  kept   as it is\n" } }} />
<Story name="Not there yet" args={{ run: { ...done, state: "agent_working", result: null } }} />
<Story name="The next attempt works" args={{ run: { ...done, state: "agent_working", result: null, attempt: 2, refusal } }} />
<Story name="A check runs" args={{ run: { ...done, state: "agent_checking", result: null } }} />
<Story name="Stopped after the last attempt" args={{ run: { ...done, state: "needs_human", result: null, attempt: 3, refusal: { ...refusal, kind: "format", reason: "/ideas/0/title: " + T("нужна строка", "a string is needed") } } }} />
<Story name="Loading" args={{ run: null }} />
<Story name="Error" args={{ run: null, failure: T("файлы запуска повреждены", "the files of the run are damaged") }} />
