// The list of the recurring tasks and the form of one. Everything comes from the plugin (Requests.cs); texts go in as text, never as HTML.
import { dayName, moment, problem, reasonWord, result, scheduleWords, T } from "./words.js";

const REFRESH_MS = 10_000;
const page = document.getElementById("page");
const form = document.getElementById("form");
const ask = document.getElementById("ask");

let state = null; // {projects, agents, records} of the plugin
let silent = false; // the last question got no answer
let opened = null; // the id of the open row
let detail = null; // its text and runs
let notice = null; // {text, task?}: what did not work
let shown = ""; // what the page is made of now
const busy = new Set(); // the records with a request on its way

/** An element with its properties and children. `data-key` finds it again after the page is made anew. */
function el(tag, props = {}, ...children) {
  const node = document.createElement(tag);
  for (const [name, value] of Object.entries(props)) {
    if (value === undefined || value === false) continue;
    if (name in node && !name.includes("-")) node[name] = value;
    else node.setAttribute(name, value);
  }
  node.append(...children.flat().filter((child) => child !== null && child !== undefined && child !== false));
  return node;
}

/** The answer of the plugin; an error is thrown with its code. */
async function call(method, path, body) {
  const answer = await fetch(`api/${path}`, { method, ...(body && { headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) }) });
  if (answer.status === 204) return null;
  const data = await answer.json().catch(() => ({}));
  if (!answer.ok) throw Object.assign(new Error(data.code ?? `status ${answer.status}`), data);
  return data;
}

const projectName = (id) => state.projects.find((one) => one.id === id)?.name;

const agentOf = ({ agent }) => state.agents.find((one) => one.plugin === agent?.plugin && one.name === agent?.name);

const agentId = ({ plugin, name }) => `${plugin}/${name}`;

const taskLink = ({ project, task }, key) => el("button", { type: "button", className: "link", "data-key": key, onclick: () => aiflow.openTask(project, task) }, task);

async function refresh() {
  try {
    state = await call("GET", "state");
    if (opened) await loadDetail(opened);
    silent = false;
  } catch {
    silent = true;
  }
  render();
}

async function loadDetail(id) {
  try {
    const answer = await call("GET", `records/${id}`);
    if (opened === id) detail = answer;
  } catch (error) {
    if (error.code !== "gone") throw error;
    if (opened === id) opened = detail = null;
  }
}

/** Does something with a record, then shows what came of it. */
async function act(id, method, path) {
  if (busy.has(id)) return;
  busy.add(id);
  notice = null;
  render();
  try {
    await call(method, path);
  } catch (error) {
    notice = { text: problem(error.code, error.reason), ...(error.task && { task: { project: error.project, task: error.task } }) };
  }
  busy.delete(id);
  await refresh();
}

function render() {
  const look = JSON.stringify([document.documentElement.lang, state, silent, opened, detail, notice, [...busy]]);
  if (look === shown) return;
  shown = look;
  const key = document.activeElement?.dataset.key;
  page.setAttribute("aria-busy", String(!state && !silent));
  page.replaceChildren(...content());
  if (key) page.querySelector(`[data-key="${CSS.escape(key)}"]`)?.focus();
}

function content() {
  const add = (key) => el("button", { type: "button", className: "main", "data-key": key, onclick: () => openForm(null) }, T("Новая запись", "New record"));
  const canAdd = state?.projects.length > 0;
  const parts = [el("header", {}, el("h1", {}, T("Повторяющиеся задачи", "Recurring tasks")), canAdd && state.records.length > 0 && add("add"))];
  if (silent) parts.push(el("p", { className: "notice error", role: "alert" }, T("Плагин не отвечает. Попробуем ещё раз.", "The plugin does not answer. The page tries again.")));
  if (notice) {
    parts.push(el("p", { className: "notice", role: "alert" }, notice.text, " ", notice.task && taskLink(notice.task, "notice")));
  }
  if (!state) return silent ? parts : [...parts, el("p", { className: "empty" }, T("Загружается…", "Loading…"))];
  if (!canAdd) parts.push(el("p", { className: "notice" }, T("В aiflow нет ни одного проекта: сначала добавьте проект на вкладке «Задачи».", "aiflow has no projects: add one on the tab \"Tasks\" first.")));
  if (state.records.length > 0) parts.push(el("ul", { className: "records" }, state.records.map(row)));
  else if (canAdd) {
    parts.push(el("div", { className: "empty" },
      el("p", {}, T("Запись ставит в очередь обычную задачу или запускает агента плагина по расписанию, например каждый понедельник в 9:00.", "A record queues a usual task or starts an agent of a plugin by a schedule, for example each Monday at 9:00.")), add("add")));
  }
  return parts;
}

function row(record) {
  const { id, name, paused, last } = record;
  const project = projectName(record.project);
  const known = record.run === "task" || record.run === "agent";
  const agent = agentOf(record);
  const off = busy.has(id); // not `disabled`: that takes the focus away
  const button = (action, text, onclick, disabled) => el("button", { type: "button", "data-key": `${action} ${id}`, onclick, disabled, "aria-disabled": off && "true", "aria-label": `${text}: ${name}` }, text);
  return el("li", { className: paused ? "record paused" : "record" },
    el("div", { className: "row" },
      el("div", { className: "what" },
        el("button", { type: "button", className: "name", "aria-expanded": String(opened === id), "data-key": `name ${id}`, onclick: () => toggle(id) }, el("span", {}, name)),
        el("div", { className: "facts" },
          el("span", { className: project ? "" : "bad" }, project ?? T(`${record.project}: нет в aiflow`, `${record.project}: not in aiflow`)),
          record.agent && el("span", {}, agent ? `${agent.title} (${agent.pluginName})` : agentId(record.agent)),
          record.problem && el("span", { className: "bad" }, record.problem),
          el("span", {}, scheduleWords(record.schedule)),
          el("span", { className: "muted" }, known ? nextWords(record, project) : problem("unknown")),
          last && el("span", {}, T("последняя: ", "last: "), outcome(last, record)))),
      el("div", { className: "actions" },
        button("run", T("Запустить сейчас", "Run now"), () => act(id, "POST", `records/${id}/run`), !known),
        paused
          ? button("pause", T("Возобновить", "Resume"), () => act(id, "POST", `records/${id}/resume`))
          : button("pause", T("Приостановить", "Pause"), () => act(id, "POST", `records/${id}/pause`)),
        button("edit", T("Изменить", "Change"), () => edit(id)),
        button("delete", T("Удалить", "Delete"), () => remove(record)))),
    last?.error && el("p", { className: "bad" }, last.error),
    opened === id && detail?.record.id === id && more());
}

function nextWords({ paused, waits, next, last, problem: reason }, project) {
  if (waits && !project) return T("запуск ждёт проекта", "the run waits for the project");
  if (waits && last?.task && !last.ended) return T("запуск ждёт конца предыдущей задачи", "the run waits for the end of the previous task");
  if (waits && reason) return T("запуск ждёт агента", "the run waits for the agent");
  if (waits) return T("запуск ждёт", "the run waits");
  if (paused) return T("приостановлена", "paused");
  return next ? `${T("следующий запуск:", "next run:")} ${moment(next)}` : T("запусков больше не будет", "there are no more runs");
}

/** A run without a task has no kind yet: it is what the record starts. */
function outcome(run, record) {
  const [text, color] = result({ ...run, kind: run.kind ?? record.run });
  return el("span", { className: color }, text);
}

/** The text and the history of the open row. */
function more() {
  const { record, text, runs } = detail;
  const input = record.run === "agent";
  const head = [T("Когда", "When"), T("Почему", "Why"), T("Задача", "Task"), T("Результат", "Result")];
  return el("div", {},
    el("h3", {}, input ? T("Вход агента", "Input of the agent") : T("Текст задачи", "Text of the task")),
    input && !text ? el("p", { className: "muted" }, T("пусто", "empty")) : el("pre", { className: "text", tabIndex: 0, "data-key": "text" }, text),
    el("h3", {}, T("История", "History")),
    runs.length === 0
      ? el("p", { className: "muted" }, T("Запусков ещё не было.", "There were no runs yet."))
      : el("table", { className: "history" },
        el("thead", {}, el("tr", {}, head.map((title) => el("th", { scope: "col" }, title)))),
        el("tbody", {}, runs.map((run) => el("tr", {},
          el("td", {}, moment(run.queuedAt ?? run.planned)),
          el("td", {}, reasonWord(run.reason), run.reason === "missed" && el("span", { className: "muted" }, ` (${T("план", "planned")} ${moment(run.planned)})`)),
          el("td", {}, run.task ? taskLink(run, `task ${run.number}`) : "—"),
          el("td", {}, outcome(run, record), run.result && el("div", { className: "given" }, run.result)))))));
}

async function toggle(id) {
  opened = opened === id ? null : id;
  detail = null;
  render();
  if (opened) await refresh();
}

function remove({ id, name }) {
  const close = () => ask.close();
  ask.replaceChildren(
    el("h2", { id: "ask-title" }, T(`Удалить «${name}»?`, `Delete "${name}"?`)),
    el("p", {}, T("Запись и её история исчезнут. Задачи, которые уже в очереди, останутся.", "The record and its history go. The tasks that are in the queue already stay.")),
    el("div", { className: "buttons" },
      el("button", { type: "button", onclick: close }, T("Отмена", "Cancel")),
      el("button", { type: "button", className: "main", onclick: () => { close(); void act(id, "DELETE", `records/${id}`); } }, T("Удалить", "Delete"))));
  ask.showModal();
}

async function edit(id) {
  try {
    openForm(await call("GET", `records/${id}`));
  } catch (error) {
    notice = { text: problem(error.code) };
    await refresh();
  }
}

/** The next full hour in the format of the field. */
function nextHour() {
  const at = new Date(Date.now() + 3_600_000);
  const two = (number) => String(number).padStart(2, "0");
  return `${at.getFullYear()}-${two(at.getMonth() + 1)}-${two(at.getDate())}T${two(at.getHours())}:00`;
}

/** The form of a record, or of a new one. It keeps the language that it was opened in. */
function openForm(old) {
  const record = old?.record;
  // the fields of the other kinds are empty in a record: they begin as in a new one
  const set = Object.entries(record?.schedule ?? {}).filter(([, value]) => value !== null && value.length !== 0);
  const was = { kind: "week", every: 24, start: nextHour(), days: [1], time: "09:00", cron: "0 9 * * 1-5", ...Object.fromEntries(set) };
  const field = (code, label, input, hint) => {
    input.id = `f-${code}`;
    input.setAttribute("aria-describedby", `e-${code}`);
    return el("div", { className: "field", "data-field": code }, el("label", { htmlFor: input.id }, label), input, hint && el("span", { className: "muted" }, hint), error(code));
  };
  const error = (code) => el("span", { className: "bad", id: `e-${code}`, "data-error": code, role: "alert" });

  const task = { id: "task", run: "task", title: T("Обычная задача", "Usual task") };
  const offered = state.agents.map((agent) => ({ ...agent, id: agentId(agent), run: "agent", agent: { plugin: agent.plugin, name: agent.name } }));
  // what the record has and nobody offers: an agent that is gone, one that was never chosen, or a kind of a newer version
  let kept;
  if (record?.run === "agent" && !agentOf(record)) {
    kept = { id: "kept", run: "agent", agent: record.agent, title: record.agent ? agentId(record.agent) : T("Выберите агента", "Select an agent"), problem: record.problem };
  } else if (record && record.run !== "agent" && record.run !== "task") {
    kept = { id: "kept", run: record.run, agent: record.agent, title: record.run, problem: problem("unknown") };
  }
  const plugins = [...new Map(state.agents.map((one) => [one.plugin, one.pluginName]))];
  const option = ({ id, title }) => el("option", { value: id }, title);
  const what = el("select", {}, kept && option(kept), option(task), plugins.map(([id, label]) =>
    el("optgroup", { label: plugins.some(([other, same]) => other !== id && same === label) ? `${label} (${id})` : label }, offered.filter((one) => one.plugin === id).map(option))));
  what.value = kept?.id ?? (record?.run === "agent" ? agentId(record.agent) : "task");
  const chosen = () => [task, kept, ...offered].find((one) => one?.id === what.value);
  const about = el("div", { className: "about", "aria-live": "polite" });

  const gone = record && !projectName(record.project);
  const project = el("select", {},
    gone && el("option", { value: record.project }, T(`${record.project}: нет в aiflow`, `${record.project}: not in aiflow`)),
    state.projects.map(({ id, name }) => el("option", { value: id }, state.projects.some((one) => one.id !== id && one.name === name) ? `${name} (${id})` : name)));
  if (record) project.value = record.project;
  const name = el("input", { type: "text", value: record?.name ?? "", maxLength: 200 });
  const text = el("textarea", { value: old?.text ?? "", maxLength: 20_000 });
  const every = el("input", { type: "number", min: 1, max: 720, step: 1, value: was.every });
  const start = el("input", { type: "datetime-local", value: was.start });
  const days = [1, 2, 3, 4, 5, 6, 7].map((day) => el("input", { type: "checkbox", value: day, checked: was.days.includes(day) }));
  const time = el("input", { type: "time", value: was.time });
  const cron = el("input", { type: "text", value: was.cron, maxLength: 200, spellcheck: false, autocomplete: "off" });
  const kind = el("select", {},
    el("option", { value: "week" }, T("По дням недели", "On days of the week")),
    el("option", { value: "hours" }, T("Каждые несколько часов", "Every few hours")),
    el("option", { value: "cron" }, "cron"));
  kind.value = was.kind;

  const parts = {
    week: el("div", { className: "field" },
      el("fieldset", { "data-field": "days", "aria-describedby": "e-days" }, el("legend", {}, T("Дни", "Days")),
        el("div", { className: "inline days" }, days.map((box) => el("label", {}, box, dayName(Number(box.value))))), error("days")),
      field("time", T("Время", "Time"), time)),
    hours: el("div", { className: "field" },
      field("every", T("Сколько часов между запусками", "Hours between the runs"), every),
      field("start", T("Первый запуск", "First run"), start)),
    cron: field("cron", T("Выражение cron", "Cron expression"), cron,
      T("Минуты, часы, день месяца, месяц, день недели. Если заданы и день месяца, и день недели, должны совпасть оба.",
        "Minutes, hours, day of the month, month, day of the week. When both the day of the month and the day of the week are set, both must match.")),
  };
  const next = el("ul", { className: "next", "aria-live": "polite" });
  const failed = el("p", { className: "bad", role: "alert" });
  const save = el("button", { type: "submit", className: "main" }, record ? T("Сохранить", "Save") : T("Создать", "Create"));

  const schedule = () => {
    switch (kind.value) {
      case "week": return { kind: "week", days: days.filter((box) => box.checked).map((box) => Number(box.value)), time: time.value };
      case "hours": return { kind: "hours", every: Number.isInteger(every.valueAsNumber) ? every.valueAsNumber : null, start: start.value };
      default: return { kind: "cron", cron: cron.value };
    }
  };

  /** Shows the error at its field, the one of another thing above the buttons. */
  function complain(code, focus) {
    for (const place of form.querySelectorAll("[data-error]")) place.textContent = "";
    for (const input of form.querySelectorAll("[aria-invalid]")) input.removeAttribute("aria-invalid");
    failed.textContent = "";
    if (!code) return;
    const at = code === "never" ? "cron" : code;
    const place = form.querySelector(`[data-error="${CSS.escape(at)}"]`);
    if (!place) {
      failed.textContent = problem(code);
      return;
    }
    place.textContent = problem(code === "text" && chosen().run === "agent" ? "input" : code);
    const input = place.closest("[data-field]").querySelector("input, select, textarea");
    input.setAttribute("aria-invalid", "true");
    if (focus) input.focus();
  }

  let asked = 0;
  let timer;
  async function preview() {
    const mine = ++asked;
    let lines = [];
    let wrong;
    try {
      lines = (await call("POST", "schedule", schedule())).next.map(moment);
    } catch (failure) {
      wrong = failure.code ?? "failed";
    }
    if (mine !== asked) return; // the fields have changed since
    complain(wrong);
    next.replaceChildren(...lines.map((line) => el("li", {}, line)));
  }
  function changed() {
    asked++;
    clearTimeout(timer);
    timer = setTimeout(preview, 300);
  }
  function show() {
    for (const [name, part] of Object.entries(parts)) part.hidden = name !== kind.value;
    changed();
  }

  const textField = field("text", "", text);
  function describe() {
    const { run, description, access, problem: reason } = chosen();
    about.replaceChildren(...[
      description && el("span", {}, description),
      access && el("span", { className: "muted" }, access === "read" ? T("только читает", "only reads") : T("может писать и запускать программы", "can write and run programs")),
      reason && el("span", { className: "bad" }, reason),
      state.agents.length === 0 && el("span", { className: "muted" }, T("Установленные плагины не дают агентов для запуска", "The installed plugins offer no agents to start")),
    ].filter(Boolean));
    textField.querySelector("label").textContent = run === "agent" ? T("Что передать агенту (необязательно)", "Input for the agent (optional)") : T("Что сделать", "What to do");
  }
  what.onchange = describe;

  const times = el("fieldset", {}, field("kind", T("Расписание", "Schedule"), kind), Object.values(parts),
    el("div", {}, el("span", { className: "muted" }, T("Ближайшие запуски по времени этого компьютера:", "The next runs, in the time of this computer:")), next));
  times.addEventListener("input", (event) => (event.target === kind ? show() : changed()));

  form.replaceChildren(el("form", {
    noValidate: true,
    onsubmit: async (event) => {
      event.preventDefault();
      if (save.disabled) return;
      clearTimeout(timer);
      asked++;
      save.disabled = true;
      try {
        await call(record ? "PUT" : "POST", record ? `records/${record.id}` : "records", {
          run: chosen().run, agent: chosen().agent, project: project.value, name: name.value, text: text.value, schedule: schedule(),
        });
        form.close();
        notice = null;
        await refresh();
      } catch (failure) {
        complain(failure.code ?? "failed", true);
      } finally {
        save.disabled = false;
      }
    },
  },
  el("h2", { id: "form-title" }, record ? T("Изменить запись", "Change the record") : T("Новая запись", "New record")),
  el("div", { className: "field" }, field("agent", T("Что запускать", "What to start"), what), about),
  field("project", T("Проект", "Project"), project),
  field("name", T("Название задачи", "Title of the task"), name),
  textField,
  times, failed,
  el("div", { className: "buttons" }, el("button", { type: "button", onclick: () => form.close() }, T("Отмена", "Cancel")), save)));
  describe();
  show();
  form.onclose = () => { asked++; clearTimeout(timer); };
  form.showModal();
}

addEventListener("aiflow:look", render);
document.addEventListener("visibilitychange", () => { if (!document.hidden) void refresh(); });
setInterval(() => { if (!document.hidden) void refresh(); }, REFRESH_MS);
await refresh();
