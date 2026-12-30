// What the browser does for the notifications of the server. A story or a test gives its own to the panel.

export interface Subscription {
  endpoint: string;
  p256dh: string;
  auth: string;
  /** The key of the server that it is for. */
  key: string;
}

export interface BrowserPush {
  supported(): boolean;
  permission(): NotificationPermission;
  /** Asks the user. Only as the answer to a press: later the browser refuses. */
  ask(): Promise<NotificationPermission>;
  find(): Promise<Subscription | null>;
  /** Installs the worker of the server and subscribes, in place of a subscription for another key. */
  subscribe(key: string): Promise<Subscription>;
  unsubscribe(): Promise<void>;
  /** Puts the worker that the server has now in place of an older one. */
  update(): Promise<void>;
  /** The user has pressed a notification, and the worker shows this page: `listener` gets the query of its link. */
  onopen(listener: (query: string) => void): () => void;
}

const base64Url = (buffer: ArrayBuffer | null | undefined): string =>
  btoa(String.fromCharCode(...new Uint8Array(buffer ?? new ArrayBuffer(0)))).replaceAll("+", "-").replaceAll("/", "_").replaceAll("=", "");

const current = async (): Promise<PushSubscription | null> =>
  (await (await navigator.serviceWorker?.getRegistration("/"))?.pushManager?.getSubscription()) ?? null;

const read = (subscription: PushSubscription): Subscription => ({
  endpoint: subscription.endpoint,
  p256dh: base64Url(subscription.getKey("p256dh")),
  auth: base64Url(subscription.getKey("auth")),
  key: base64Url(subscription.options.applicationServerKey),
});

export const browserPush: BrowserPush = {
  supported: () => "serviceWorker" in navigator && "PushManager" in window && "Notification" in window,
  permission: () => Notification.permission,
  ask: () => Notification.requestPermission(),

  async find() {
    const subscription = await current();
    return subscription && read(subscription);
  },

  async subscribe(key) {
    await navigator.serviceWorker.register("/sw.js");
    const { pushManager } = await navigator.serviceWorker.ready;
    const old = await pushManager.getSubscription();
    if (old && read(old).key !== key) await old.unsubscribe();
    return read(await pushManager.subscribe({ userVisibleOnly: true, applicationServerKey: key }));
  },

  async unsubscribe() {
    await (await current())?.unsubscribe();
  },

  async update() {
    await (await navigator.serviceWorker.getRegistration("/"))?.update();
  },

  onopen(listener) {
    const worker = navigator.serviceWorker as ServiceWorkerContainer | undefined; // not on a page without https
    const onmessage = ({ data }: MessageEvent<{ type?: unknown; query?: unknown } | null>) => {
      if ((data?.type === "takt-open" || data?.type === "aiflow-open") && typeof data.query === "string") listener(data.query);
    };
    worker?.addEventListener("message", onmessage);
    worker?.startMessages();
    return () => worker?.removeEventListener("message", onmessage);
  },
};
