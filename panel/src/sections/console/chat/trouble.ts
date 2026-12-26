// Why a chat of the panel on the server gets nothing now, and what helps.
import { T } from "../../../lib/lang.svelte.ts";
import type { Project } from "../../../lib/types.ts";

/**
 * `offline`: the computer is not connected. `blocked`: the proxy of the server lets no WebSocket through. With both the chat goes on by
 * itself. The others are the end of this chat here: `off`, the computer does not give its chats; `revoked`, the server has let the computer
 * go; `limit`, too many open chats; `large`, the history is too large for the server.
 */
export type Channel = "" | "offline" | "blocked" | "off" | "revoked" | "limit" | "large";

const ENDS: Channel[] = ["off", "revoked", "limit", "large"];
export const isEnd = (channel: Channel): boolean => ENDS.includes(channel);

/** The end that the server tells in `closed`. */
export const endOf = (reason: string): Channel => (reason === "revoked" || reason === "limit" ? reason : "off");

/** The error of the answer without a history. */
export function channelOf(error: string | undefined): Channel {
  return error === "node_offline" ? "offline" : error === "chats_off" ? "off" : error === "history_too_large" ? "large" : "";
}

const NGINX = "proxy_http_version 1.1; proxy_set_header Upgrade $http_upgrade; proxy_set_header Connection \"upgrade\";";

/** An empty string: nothing to say. `sending`: a message of the user is on its way. */
export function troubleText(channel: Channel, project: Project | undefined, sending: boolean): string {
  switch (channel) {
    case "":
      return "";
    case "offline": {
      if (project?.node?.online && !project.node.live)
        return T(`Компьютер на связи, но канал чатов ещё не открыт. Если так дольше минуты, прокси сервера не пропускает WebSocket. Для nginx нужны строки: ${NGINX}`,
          `The computer is connected, but the channel for the chats is not open yet. If this lasts longer than a minute, the proxy of the server lets no WebSocket through. nginx needs these lines: ${NGINX}`);
      const text = T("Компьютер не подключён к серверу. Чат продолжится сам, когда он появится.", "The computer is not connected to the server. The chat goes on by itself when it is back.");
      return sending
        ? text + T(" Сообщение ждёт его до 10 минут, потом вернётся в поле.", " Your message waits for it up to 10 minutes, then it returns into the field.")
        : text;
    }
    case "blocked":
      return T(`Прокси сервера не пропускает WebSocket: новые сообщения здесь не появятся. Для nginx нужны строки: ${NGINX}`,
        `The proxy of the server lets no WebSocket through: new messages do not appear here. nginx needs these lines: ${NGINX}`);
    case "off":
      return T("Чаты через сервер выключены на этом компьютере. Когда их включат, откройте чат ещё раз.",
        "Chats through the server are off on this computer. When they are on again, open the chat once more.");
    case "revoked":
      return T("Сервер отключил этот компьютер: чат здесь больше не обновляется.", "The server has disconnected this computer: the chat is not updated here any more.");
    case "limit":
      return T("Открыто слишком много чатов: закройте лишние вкладки и откройте этот чат ещё раз.", "Too many chats are open: close some tabs and open this chat once more.");
    case "large":
      return T("История этой сессии слишком большая для сервера: откройте её в локальной панели.", "The history of this session is too large for the server: open it in the local panel.");
  }
}
