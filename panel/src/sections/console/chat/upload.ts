// The files of a message on the server: its limits, and why a file did not get there. The local panel leaves its limits to the service.
import { ApiError } from "../../../lib/api.ts";
import { T } from "../../../lib/lang.svelte.ts";

const MB = 1024 * 1024;
export const MAX_FILE = 10 * MB;
export const MAX_FILES = 20;
/** The time for all files of a message. The server keeps a file for 30 minutes. */
export const UPLOADS_MS = 20 * 60_000;

/** The files that fit beside `had` others, and what to say about the rest; an empty string: all fit. */
export function fitting(picked: File[], had: number): { files: File[]; refused: string } {
  const small = picked.filter((file) => file.size <= MAX_FILE);
  const files = small.slice(0, Math.max(0, MAX_FILES - had));
  const names = (left: File[]) => left.map((file) => file.name).join(", ");
  const large = picked.filter((file) => file.size > MAX_FILE);
  const extra = small.slice(files.length);
  return {
    files,
    refused: [
      large.length && T(`Больше 10 МБ, не приложено: ${names(large)}`, `Over 10 MB, not attached: ${names(large)}`),
      extra.length && T(`В сообщении не больше ${MAX_FILES} файлов, не приложено: ${names(extra)}`, `A message takes at most ${MAX_FILES} files, not attached: ${names(extra)}`),
    ].filter(Boolean).join(". "),
  };
}

const NGINX = "client_max_body_size 11m;";

/** Why the upload of a file failed. */
export function uploadError(error: unknown): string {
  if (!(error instanceof ApiError)) {
    if ((error as Error).name === "TimeoutError") return T("файлы не загрузились на сервер за 20 минут", "the files did not get to the server in 20 minutes");
    return T(`связь с сервером оборвалась. Возможно, его прокси не принимает файлы такого размера: для nginx нужна строка ${NGINX}`,
      `the connection to the server broke. Its proxy may not take files of this size: nginx needs the line ${NGINX}`);
  }
  switch (error.data.error) {
    case "too_large":
      return T("файл больше 10 МБ", "the file has over 10 MB");
    case "storage_full":
      return T("на сервере сейчас нет места для файлов, попробуйте через несколько минут", "the server has no room for files now, try again in some minutes");
    case "chats_off":
      return T("чаты через сервер выключены на этом компьютере", "chats through the server are off on this computer");
  }
  if (error.status === 413) return T(`прокси сервера не принимает файлы такого размера. Для nginx нужна строка ${NGINX}`, `the proxy of the server does not take files of this size. nginx needs the line ${NGINX}`);
  return error.message;
}
