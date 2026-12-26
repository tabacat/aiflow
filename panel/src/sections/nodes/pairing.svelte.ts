import { ApiError, isSilent, type Api } from "../../lib/api.ts";
import type { NewPairing, PairingState, ServerNode } from "./types.ts";

const POLL_MS = 2000;
const TICK_MS = 1000;
/** What a new code lives. */
const LIFE_S = 600;

/** One window "Connect a computer": asks the server for a code and watches its use until the window closes. */
export class Pairing {
  status = $state<"loading" | "waiting" | "expired" | "failed">("loading");
  made = $state.raw<NewPairing | null>(null);
  error = $state("");
  #madeAt = 0;
  #now = $state(0);
  /**
   * The seconds that are left, counted from the arrival of the code: the clock of this computer can differ from the clock of
   * the server, and then `expires_at` holds the countdown still or shortens it. Only the server decides that the code has expired.
   */
  readonly left = $derived(this.made ? Math.max(0, LIFE_S - Math.round((this.#now - this.#madeAt) / 1000)) : 0);

  readonly #api: Api;
  readonly #onused: (node: ServerNode | undefined) => void;
  /** Of the present code: an answer about an earlier one changes nothing. */
  #round = 0;
  #poll: ReturnType<typeof setTimeout> | undefined;
  #tick: ReturnType<typeof setInterval> | undefined;

  constructor(api: Api, onused: (node: ServerNode | undefined) => void) {
    this.#api = api;
    this.#onused = onused;
    void this.create();
  }

  create = async (): Promise<void> => {
    this.stop();
    const round = this.#round;
    this.status = "loading";
    this.made = null;
    try {
      const made = await this.#api.post<NewPairing>("/api/nodes/pairings");
      if (round !== this.#round) return;
      this.#now = this.#madeAt = Date.now();
      this.made = made;
      this.status = "waiting";
      this.#tick = setInterval(() => (this.#now = Date.now()), TICK_MS);
      this.#watch(made.id, round);
    } catch (failure) {
      if (round !== this.#round || isSilent(failure)) return;
      this.error = (failure as Error).message;
      this.status = "failed";
    }
  };

  /** Forgets the code of this window. */
  stop(): void {
    this.#round++;
    clearTimeout(this.#poll);
    clearInterval(this.#tick);
  }

  #watch(id: string, round: number): void {
    this.#poll = setTimeout(() => void this.#ask(id, round), POLL_MS);
  }

  async #ask(id: string, round: number): Promise<void> {
    let answer: PairingState | null = null;
    try {
      answer = await this.#api.get<PairingState>(`/api/nodes/pairings/${encodeURIComponent(id)}`);
    } catch (failure) {
      if (failure instanceof ApiError && failure.silent) return;
      // The next question can work: the code goes on without us.
    }
    if (round !== this.#round) return;
    if (answer?.status === "used") {
      this.stop();
      this.#onused(answer.node);
    } else if (answer?.status === "expired") {
      this.stop();
      this.made = null;
      this.status = "expired";
    } else this.#watch(id, round);
  }
}
