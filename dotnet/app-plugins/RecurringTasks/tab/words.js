// The words of the page in both languages. aiflow.js sets the language of the root element, also while the page is open.
const russian = () => document.documentElement.lang === "ru";
export const T = (ru, en) => (russian() ? ru : en);

/** The form of a Russian word for a number. */
const many = (n, one, few, rest) =>
  n % 10 === 1 && n % 100 !== 11 ? one : n % 10 >= 2 && n % 10 <= 4 && (n % 100 < 10 || n % 100 > 20) ? few : rest;

/** The days of a week from Monday; 1 January 2024 was one. */
export const dayName = (day) =>
  new Intl.DateTimeFormat(russian() ? "ru" : "en", { weekday: "short", timeZone: "UTC" }).format(Date.UTC(2024, 0, day));

/** A moment in the local time, with the year only when it is another one. */
export function moment(iso) {
  const at = new Date(iso);
  const year = at.getFullYear() === new Date().getFullYear() ? {} : { year: "numeric" };
  return new Intl.DateTimeFormat(russian() ? "ru" : "en-GB", { weekday: "short", day: "numeric", month: "short", hour: "2-digit", minute: "2-digit", ...year }).format(at);
}

export function scheduleWords({ kind, every, start, days, time, cron }) {
  if (kind === "hours") {
    const often = every === 1 ? T("Каждый час", "Every hour") : T(`${many(every, "Каждый", "Каждые", "Каждые")} ${every} ${many(every, "час", "часа", "часов")}`, `Every ${every} hours`);
    return `${often}, ${T("начиная с", "from")} ${moment(start)}`;
  }
  if (kind === "week") return `${days.length === 7 ? T("Каждый день", "Every day") : days.map(dayName).join(", ")} ${T("в", "at")} ${time}`;
  return `cron ${cron}`;
}

export function reasonWord(reason) {
  if (reason === "manual") return T("вручную", "by hand");
  if (reason === "missed") return T("с опозданием", "late");
  return T("по расписанию", "by schedule");
}

/** What became of a run: the words and the class of their colour. */
export function result({ kind, task, state, pullRequest, error }) {
  if (kind === "agent") {
    if (!task) return [error ? T("не запущен, будет повтор", "not started, will be tried again") : T("запускается", "starts"), "wait"];
    if (state === "done") return [T("готово", "done"), "ok"];
    if (state === "cancelled") return [T("отменён", "cancelled"), "muted"];
  }
  if (!task) return [error ? T("не поставлена, будет повтор", "not queued, will be tried again") : T("ставится в очередь", "goes into the queue"), "wait"];
  const pr = pullRequest ? ` (PR ${pullRequest})` : "";
  switch (state) {
    case "merged": return [T("смержена", "merged") + pr, "ok"];
    case "done": return [T("завершена", "done") + pr, "ok"];
    case "cancelled": return [T("отменена", "cancelled") + pr, "muted"];
    case "not_found": return [T("задача не найдена", "task not found"), "muted"];
    case "needs_user": case "plan_review": case "answered": return [T("ждёт вас", "waits for you") + pr, "wait"];
    case "queued": return [T("в очереди", "in the queue"), ""];
    default: return [T("в работе", "in work") + pr, ""];
  }
}

/** The texts of the codes that the plugin answers with. */
export function problem(code, reason) {
  switch (code) {
    case "name": return T("Нужно название до 200 знаков", "A name of up to 200 characters is needed");
    case "text": return T("Нужен текст задачи до 20 000 знаков", "A text of up to 20,000 characters is needed");
    case "input": return T("Не больше 20 000 знаков", "Up to 20,000 characters");
    case "agent": return T("Выберите, что запускать", "Select what to start");
    case "no_agent": return `${T("Агент сейчас не запускается:", "The agent cannot start now:")} ${reason}`;
    case "project": return T("Выберите проект", "Select a project");
    case "every": return T("Целое число часов от 1 до 720", "A whole number of hours from 1 to 720");
    case "start": return T("Нужны дата и время", "A date and a time are needed");
    case "days": return T("Отметьте хотя бы один день", "Tick at least one day");
    case "time": return T("Нужно время", "A time is needed");
    case "cron": return T("Нужны пять полей: минуты, часы, день месяца, месяц, день недели", "Five fields are needed: minutes, hours, day of the month, month, day of the week");
    case "never": return T("По такому выражению запусков не будет никогда", "This expression never comes");
    case "too_many": return T("Записей уже 100, больше нельзя", "There are 100 records already, no more are allowed");
    case "gone": return T("Этой записи больше нет", "This record is gone");
    case "unfinished": return T("Предыдущая задача ещё не закончена:", "The previous task is not finished:");
    case "no_project": return T("Проекта этой записи нет в aiflow", "aiflow does not have the project of this record");
    case "unknown": return T("Запись сделана более новой версией плагина: обновите плагин", "A newer version of the plugin made this record: update the plugin");
    case "changed": return T("Запись только что изменилась, попробуйте ещё раз", "The record has just changed, try again");
    default: return T("Не получилось. Причина может быть в журнале плагина", "It did not work. The reason can be in the log of the plugin");
  }
}
