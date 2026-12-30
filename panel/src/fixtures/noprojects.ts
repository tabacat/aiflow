// Captured from the demo panel by `npm run fixtures`: do not edit.
import type { PanelState } from "../lib/types.ts";

export default {
 "version": "0.0.0",
 "lang": "ru",
 "service": true,
 "now": "2026-12-30T04:52:43+00:00",
 "node": null,
 "limits": {
  "warn_percent": 90,
  "providers": [
   {
    "id": "claude",
    "name": "Claude",
    "plan": "Max",
    "source": "claude_code",
    "source_label": "Claude Code",
    "status": "ok",
    "reason": null,
    "note": null,
    "fetched_at": "2026-12-30T04:51:43+00:00",
    "state": "pace",
    "windows": [
     {
      "id": "five_hour",
      "state": "ok",
      "used_percent": 34,
      "resets_at": "2026-12-30T06:52:43+00:00",
      "window_seconds": 18000,
      "started_at": "2026-12-30T01:52:43+00:00",
      "elapsed": 0.6,
      "target_percent": 60,
      "runs_out_at": null
     },
     {
      "id": "week",
      "state": "pace",
      "used_percent": 62,
      "resets_at": "2027-01-03T01:16:43+00:00",
      "window_seconds": 604800,
      "started_at": "2026-12-27T01:16:43+00:00",
      "elapsed": 0.45,
      "target_percent": 45,
      "runs_out_at": "2027-01-01T13:52:43+00:00"
     }
    ]
   },
   {
    "id": "opencode",
    "name": "opencode",
    "plan": "Go",
    "source": "opencode_api",
    "source_label": "opencode Go",
    "status": "ok",
    "reason": null,
    "note": null,
    "fetched_at": "2026-12-30T04:49:43+00:00",
    "state": "out",
    "windows": [
     {
      "id": "five_hour",
      "state": "high",
      "used_percent": 93,
      "resets_at": "2026-12-30T06:22:43+00:00",
      "window_seconds": 18000,
      "started_at": "2026-12-30T01:22:43+00:00",
      "elapsed": 0.7,
      "target_percent": 70,
      "runs_out_at": null
     },
     {
      "id": "week",
      "state": "out",
      "used_percent": 100,
      "resets_at": "2026-12-31T14:28:43+00:00",
      "window_seconds": 604800,
      "started_at": "2026-12-24T14:28:43+00:00",
      "elapsed": 0.8,
      "target_percent": 80,
      "runs_out_at": null
     },
     {
      "id": "month",
      "state": "idle",
      "used_percent": 0,
      "resets_at": null,
      "window_seconds": 2592000,
      "started_at": null,
      "elapsed": null,
      "target_percent": null,
      "runs_out_at": null
     }
    ]
   },
   {
    "id": "codex",
    "name": "Codex",
    "plan": "Plus",
    "source": "codex_app_server",
    "source_label": "Codex",
    "status": "ok",
    "reason": null,
    "note": null,
    "fetched_at": "2026-12-30T04:50:43+00:00",
    "state": "ok",
    "windows": [
     {
      "id": "week",
      "state": "ok",
      "used_percent": 28,
      "resets_at": "2027-01-02T16:52:43+00:00",
      "window_seconds": 604800,
      "started_at": "2026-12-26T16:52:43+00:00",
      "elapsed": 0.5,
      "target_percent": 50,
      "runs_out_at": null
     }
    ]
   },
   {
    "id": "antigravity",
    "name": "Antigravity (Gemini)",
    "plan": null,
    "source": "antigravity_cli",
    "source_label": "Antigravity CLI",
    "status": "ok",
    "reason": null,
    "note": null,
    "fetched_at": "2026-12-30T04:50:43+00:00",
    "state": "ok",
    "windows": [
     {
      "id": "five_hour",
      "state": "ok",
      "used_percent": 18,
      "resets_at": "2026-12-30T08:07:43+00:00",
      "window_seconds": 18000,
      "started_at": "2026-12-30T03:07:43+00:00",
      "elapsed": 0.35,
      "target_percent": 35,
      "runs_out_at": null
     },
     {
      "id": "week",
      "state": "ok",
      "used_percent": 42,
      "resets_at": "2027-01-02T08:28:43+00:00",
      "window_seconds": 604800,
      "started_at": "2026-12-26T08:28:43+00:00",
      "elapsed": 0.55,
      "target_percent": 55,
      "runs_out_at": null
     }
    ]
   },
   {
    "id": "antigravity_3p",
    "name": "Antigravity (Claude/GPT)",
    "plan": null,
    "source": "antigravity_cli",
    "source_label": "Antigravity CLI",
    "status": "ok",
    "reason": null,
    "note": null,
    "fetched_at": "2026-12-30T04:50:43+00:00",
    "state": "ok",
    "windows": [
     {
      "id": "five_hour",
      "state": "idle",
      "used_percent": 0,
      "resets_at": null,
      "window_seconds": 18000,
      "started_at": null,
      "elapsed": null,
      "target_percent": null,
      "runs_out_at": null
     },
     {
      "id": "week",
      "state": "ok",
      "used_percent": 15,
      "resets_at": "2027-01-03T09:40:43+00:00",
      "window_seconds": 604800,
      "started_at": "2026-12-27T09:40:43+00:00",
      "elapsed": 0.4,
      "target_percent": 40,
      "runs_out_at": null
     }
    ]
   }
  ],
  "holds": []
 },
 "app_plugins": [
  {
   "id": "acme-board",
   "name": "Acme Board",
   "version": "1.2.0",
   "state": "running"
  },
  {
   "id": "acme-mail",
   "name": "Acme Mail",
   "version": "1.2.0",
   "state": "failed"
  }
 ],
 "project_groups": [],
 "projects": []
} satisfies PanelState as PanelState;
