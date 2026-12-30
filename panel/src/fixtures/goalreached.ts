// Captured from the demo panel by `npm run fixtures`: do not edit.
import type { PanelState } from "../lib/types.ts";

export default {
 "version": "0.0.0",
 "lang": "ru",
 "service": true,
 "now": "2026-12-30T04:52:43+00:00",
 "node": null,
 "limits": null,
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
 "projects": [
  {
   "key": "analytics",
   "name": "analytics",
   "root": "~/projects/analytics",
   "sessions_loading": false,
   "version": "0.0.0",
   "lang": "ru",
   "repo": "analytics",
   "repo_url": "https://github.com/example/analytics",
   "base": "main",
   "base_ci": {
    "state": "ok",
    "branch": "main",
    "sha": "9f8e7d6c5b4a",
    "checked_at": "2026-12-30T04:49:43+00:00",
    "url": "https://github.com/example/demo/actions?query=branch%3Amain",
    "workflows": [
     {
      "name": "CI",
      "state": "ok",
      "at": "2026-12-30T04:44:43+00:00",
      "url": null
     },
     {
      "name": "CD",
      "state": "ok",
      "at": "2026-12-30T04:44:43+00:00",
      "url": null
     }
    ]
   },
   "manual_workflows": [
    {
     "id": 1,
     "path": ".github/workflows/cd.yml",
     "name": "CD",
     "inputs": [
      {
       "name": "target",
       "type": "choice",
       "description": "Where to deploy",
       "required": true,
       "default": "staging",
       "options": [
        "staging",
        "production"
       ]
      },
      {
       "name": "version",
       "type": "string",
       "description": "Version to deploy",
       "required": true,
       "default": "",
       "options": []
      },
      {
       "name": "dry_run",
       "type": "boolean",
       "description": "Only show what would change",
       "required": false,
       "default": "true",
       "options": []
      }
     ],
     "last": null
    },
    {
     "id": 2,
     "path": ".github/workflows/refresh-mart.yml",
     "name": "refresh-mart",
     "inputs": [],
     "last": {
      "state": "ok",
      "url": null,
      "at": "2026-12-30T01:42:43+00:00"
     }
    }
   ],
   "cd": null,
   "paused": null,
   "review_hold": null,
   "review_lock": false,
   "concurrency": 2,
   "can_design": true,
   "monitor_pid": 4242,
   "tick_error": null,
   "usage": {},
   "cost": 0,
   "unpriced": [],
   "coordinator": null,
   "tasks": [
    {
     "id": "funnel-dashboard",
     "title": "Дашборд воронки продаж: от визита до оплаты",
     "state": "done",
     "label": "выполнено",
     "kind": "goal",
     "answer": null,
     "stage": 7,
     "skipped": [],
     "complexity": "complex",
     "pr": null,
     "pr_state": null,
     "pr_url": null,
     "rounds": 0,
     "max_rounds": 5,
     "allowed_paths": [],
     "tokens": 0,
     "cycles": {},
     "steps": [
      {
       "step": 0,
       "minutes": 200,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 1,
       "minutes": 200,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 2,
       "minutes": 200,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 3,
       "minutes": 200,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 4,
       "minutes": 200,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 5,
       "minutes": 200,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 6,
       "minutes": 200,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 7,
       "minutes": 200,
       "human_minutes": 0,
       "cycles": {}
      }
     ],
     "usage": {},
     "cost": 0,
     "session": {
      "role": "goal",
      "id": "demo-goal",
      "state": "idle",
      "waiting": false
     },
     "sessions": [],
     "session_steps": {
      "items": [],
      "rounds": []
     },
     "session_now": null,
     "pending": [],
     "needs": null,
     "action": null,
     "hold": null,
     "limit_hold": null,
     "activity": null,
     "waits_for": [],
     "serve": [],
     "ci": null,
     "ci_checks": null,
     "step_scripts": [],
     "scripts_pending": false,
     "models": {},
     "reviewer_session": null,
     "depends_on": [],
     "state_at": "2026-12-29T19:59:43+00:00",
     "split_of": null,
     "split_into": [],
     "goal": null,
     "goal_round": null,
     "goal_info": {
      "state": "reached",
      "round": 3,
      "max": 10,
      "tasks": 7,
      "finished": 7,
      "text": "цель достигнута за 3 круга",
      "log": [
       {
        "round": 1,
        "summary": "Собрать события воронки в витрину: события, витрина, тесты.",
        "tasks": [
         "funnel-events",
         "funnel-mart",
         "funnel-tests"
        ],
        "at": "2026-12-29T03:52:43+00:00",
        "total": 3,
        "merged": 3,
        "running": 0,
        "human": 0,
        "dropped": 0
       },
       {
        "round": 2,
        "summary": "Недельный отчёт и SQL для дашборда.",
        "tasks": [
         "weekly-report",
         "funnel-sql"
        ],
        "at": "2026-12-29T12:12:43+00:00",
        "total": 2,
        "merged": 2,
        "running": 0,
        "human": 0,
        "dropped": 0
       },
       {
        "round": 3,
        "summary": "Страница дашборда и алерты по падению конверсии.",
        "tasks": [
         "funnel-page",
         "funnel-alerts"
        ],
        "at": "2026-12-29T20:32:43+00:00",
        "total": 2,
        "merged": 2,
        "running": 0,
        "human": 0,
        "dropped": 0
       }
      ]
     },
     "created_at": "2026-12-29T02:12:43+00:00",
     "updated_at": "2026-12-29T19:59:43+00:00",
     "active_at": "2026-12-29T19:59:43+00:00",
     "open_url": null,
     "launching": false,
     "review_lock": false,
     "amendments": 0,
     "amend_pending": 0,
     "wants_paths": [],
     "questions": [],
     "asks_paths": false
    },
    {
     "id": "funnel-events",
     "title": "События воронки в хранилище",
     "state": "merged",
     "label": "смержено",
     "kind": "task",
     "answer": null,
     "stage": 7,
     "skipped": [],
     "complexity": "complex",
     "pr": 300,
     "pr_state": "merged",
     "pr_url": "https://github.com/example/demo/pull/300",
     "rounds": 1,
     "max_rounds": 5,
     "allowed_paths": [],
     "tokens": 0,
     "cycles": {},
     "steps": [
      {
       "step": 0,
       "minutes": 187,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 1,
       "minutes": 187,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 2,
       "minutes": 187,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 3,
       "minutes": 187,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 4,
       "minutes": 187,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 5,
       "minutes": 187,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 6,
       "minutes": 187,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 7,
       "minutes": 187,
       "human_minutes": 0,
       "cycles": {}
      }
     ],
     "usage": {},
     "cost": 0,
     "session": null,
     "sessions": [
      {
       "id": "c-funnel-events-plan",
       "role": "planner",
       "n": 1,
       "started_at": "2026-12-29T02:32:43+00:00",
       "state": "ended",
       "model": "claude-sonnet-5-5",
       "context": 18,
       "cost": 0.09,
       "tokens": 48000
      },
      {
       "id": "c-funnel-events-work",
       "role": "worker",
       "n": 2,
       "started_at": "2026-12-29T03:02:43+00:00",
       "state": "ended",
       "model": "claude-sonnet-5-5",
       "context": 18,
       "cost": 0.09,
       "tokens": 48000
      },
      {
       "id": "c-funnel-events-r1-review",
       "role": "reviewer",
       "n": 3,
       "started_at": "2026-12-29T04:52:43+00:00",
       "state": "ended",
       "model": "deepseek-v4 · opencode"
      },
      {
       "id": "c-funnel-events-r1-fix",
       "role": "worker",
       "n": 4,
       "started_at": "2026-12-29T05:07:43+00:00",
       "state": "ended",
       "model": "claude-sonnet-5-5",
       "context": 41,
       "cost": 0.89,
       "tokens": 211000
      },
      {
       "id": "c-funnel-events-r2-review",
       "role": "reviewer",
       "n": 5,
       "started_at": "2026-12-29T05:27:43+00:00",
       "state": "ended",
       "model": "deepseek-v4 · opencode"
      }
     ],
     "session_steps": {
      "items": [
       {
        "key": "plan",
        "kind": "claude",
        "sid": "c-funnel-events-plan",
        "role": "planner",
        "step": 1,
        "round": null,
        "half": null,
        "label": "План",
        "started_at": "2026-12-29T02:32:43+00:00",
        "state": "ended"
       },
       {
        "key": "work",
        "kind": "claude",
        "sid": "c-funnel-events-work",
        "role": "worker",
        "step": 3,
        "round": null,
        "half": null,
        "label": "Реализация",
        "started_at": "2026-12-29T03:02:43+00:00",
        "state": "ended"
       },
       {
        "key": "r1-review",
        "kind": "reviewer",
        "sid": "c-funnel-events-r1-review",
        "role": "reviewer",
        "step": 5,
        "round": 1,
        "half": "review",
        "label": "р1 · ревью",
        "started_at": "2026-12-29T04:52:43+00:00",
        "state": "ended"
       },
       {
        "key": "r1-fix",
        "kind": "claude",
        "sid": "c-funnel-events-r1-fix",
        "role": "worker",
        "step": 5,
        "round": 1,
        "half": "fix",
        "label": "р1 · правки",
        "started_at": "2026-12-29T05:07:43+00:00",
        "state": "ended"
       },
       {
        "key": "r2-review",
        "kind": "reviewer",
        "sid": "c-funnel-events-r2-review",
        "role": "reviewer",
        "step": 5,
        "round": 2,
        "half": "review",
        "label": "р2 · ревью",
        "started_at": "2026-12-29T05:27:43+00:00",
        "state": "ended"
       }
      ],
      "rounds": [
       {
        "n": 1,
        "review": {
         "key": "r1-review",
         "state": "done"
        },
        "fix": {
         "key": "r1-fix",
         "state": "done"
        },
        "approved": false
       },
       {
        "n": 2,
        "review": {
         "key": "r2-review",
         "state": "done"
        },
        "fix": null,
        "approved": true
       }
      ]
     },
     "session_now": null,
     "pending": [],
     "needs": null,
     "action": null,
     "hold": null,
     "limit_hold": null,
     "activity": null,
     "waits_for": [],
     "serve": [],
     "ci": null,
     "ci_checks": null,
     "step_scripts": [],
     "scripts_pending": false,
     "models": {},
     "reviewer_session": null,
     "depends_on": [],
     "state_at": "2026-12-29T05:52:43+00:00",
     "split_of": null,
     "split_into": [],
     "goal": "funnel-dashboard",
     "goal_round": 1,
     "goal_info": null,
     "created_at": "2026-12-29T03:52:43+00:00",
     "updated_at": "2026-12-29T05:52:43+00:00",
     "active_at": "2026-12-29T20:32:43+00:00",
     "open_url": null,
     "launching": false,
     "review_lock": false,
     "amendments": 0,
     "amend_pending": 0,
     "wants_paths": [],
     "questions": [],
     "asks_paths": false
    },
    {
     "id": "funnel-mart",
     "title": "Витрина воронки продаж",
     "state": "merged",
     "label": "смержено",
     "kind": "task",
     "answer": null,
     "stage": 7,
     "skipped": [],
     "complexity": "complex",
     "pr": 301,
     "pr_state": "merged",
     "pr_url": "https://github.com/example/demo/pull/301",
     "rounds": 1,
     "max_rounds": 5,
     "allowed_paths": [],
     "tokens": 0,
     "cycles": {},
     "steps": [
      {
       "step": 0,
       "minutes": 175,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 1,
       "minutes": 175,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 2,
       "minutes": 175,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 3,
       "minutes": 175,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 4,
       "minutes": 175,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 5,
       "minutes": 175,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 6,
       "minutes": 175,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 7,
       "minutes": 175,
       "human_minutes": 0,
       "cycles": {}
      }
     ],
     "usage": {},
     "cost": 0,
     "session": null,
     "sessions": [
      {
       "id": "c-funnel-mart-plan",
       "role": "planner",
       "n": 1,
       "started_at": "2026-12-29T04:12:43+00:00",
       "state": "ended",
       "model": "claude-sonnet-5-5",
       "context": 18,
       "cost": 0.09,
       "tokens": 48000
      },
      {
       "id": "c-funnel-mart-work",
       "role": "worker",
       "n": 2,
       "started_at": "2026-12-29T04:42:43+00:00",
       "state": "ended",
       "model": "claude-sonnet-5-5",
       "context": 18,
       "cost": 0.09,
       "tokens": 48000
      },
      {
       "id": "c-funnel-mart-r1-review",
       "role": "reviewer",
       "n": 3,
       "started_at": "2026-12-29T06:32:43+00:00",
       "state": "ended",
       "model": "deepseek-v4 · opencode"
      },
      {
       "id": "c-funnel-mart-r1-fix",
       "role": "worker",
       "n": 4,
       "started_at": "2026-12-29T06:47:43+00:00",
       "state": "ended",
       "model": "claude-sonnet-5-5",
       "context": 41,
       "cost": 0.89,
       "tokens": 211000
      },
      {
       "id": "c-funnel-mart-r2-review",
       "role": "reviewer",
       "n": 5,
       "started_at": "2026-12-29T07:07:43+00:00",
       "state": "ended",
       "model": "deepseek-v4 · opencode"
      }
     ],
     "session_steps": {
      "items": [
       {
        "key": "plan",
        "kind": "claude",
        "sid": "c-funnel-mart-plan",
        "role": "planner",
        "step": 1,
        "round": null,
        "half": null,
        "label": "План",
        "started_at": "2026-12-29T04:12:43+00:00",
        "state": "ended"
       },
       {
        "key": "work",
        "kind": "claude",
        "sid": "c-funnel-mart-work",
        "role": "worker",
        "step": 3,
        "round": null,
        "half": null,
        "label": "Реализация",
        "started_at": "2026-12-29T04:42:43+00:00",
        "state": "ended"
       },
       {
        "key": "r1-review",
        "kind": "reviewer",
        "sid": "c-funnel-mart-r1-review",
        "role": "reviewer",
        "step": 5,
        "round": 1,
        "half": "review",
        "label": "р1 · ревью",
        "started_at": "2026-12-29T06:32:43+00:00",
        "state": "ended"
       },
       {
        "key": "r1-fix",
        "kind": "claude",
        "sid": "c-funnel-mart-r1-fix",
        "role": "worker",
        "step": 5,
        "round": 1,
        "half": "fix",
        "label": "р1 · правки",
        "started_at": "2026-12-29T06:47:43+00:00",
        "state": "ended"
       },
       {
        "key": "r2-review",
        "kind": "reviewer",
        "sid": "c-funnel-mart-r2-review",
        "role": "reviewer",
        "step": 5,
        "round": 2,
        "half": "review",
        "label": "р2 · ревью",
        "started_at": "2026-12-29T07:07:43+00:00",
        "state": "ended"
       }
      ],
      "rounds": [
       {
        "n": 1,
        "review": {
         "key": "r1-review",
         "state": "done"
        },
        "fix": {
         "key": "r1-fix",
         "state": "done"
        },
        "approved": false
       },
       {
        "n": 2,
        "review": {
         "key": "r2-review",
         "state": "done"
        },
        "fix": null,
        "approved": true
       }
      ]
     },
     "session_now": null,
     "pending": [],
     "needs": null,
     "action": null,
     "hold": null,
     "limit_hold": null,
     "activity": null,
     "waits_for": [],
     "serve": [],
     "ci": null,
     "ci_checks": null,
     "step_scripts": [],
     "scripts_pending": false,
     "models": {},
     "reviewer_session": null,
     "depends_on": [],
     "state_at": "2026-12-29T07:32:43+00:00",
     "split_of": null,
     "split_into": [],
     "goal": "funnel-dashboard",
     "goal_round": 1,
     "goal_info": null,
     "created_at": "2026-12-29T05:32:43+00:00",
     "updated_at": "2026-12-29T07:32:43+00:00",
     "active_at": "2026-12-29T21:06:43+00:00",
     "open_url": null,
     "launching": false,
     "review_lock": false,
     "amendments": 0,
     "amend_pending": 0,
     "wants_paths": [],
     "questions": [],
     "asks_paths": false
    },
    {
     "id": "funnel-tests",
     "title": "Тесты витрины воронки",
     "state": "merged",
     "label": "смержено",
     "kind": "task",
     "answer": null,
     "stage": 7,
     "skipped": [],
     "complexity": "complex",
     "pr": 302,
     "pr_state": "merged",
     "pr_url": "https://github.com/example/demo/pull/302",
     "rounds": 1,
     "max_rounds": 5,
     "allowed_paths": [],
     "tokens": 0,
     "cycles": {},
     "steps": [
      {
       "step": 0,
       "minutes": 172,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 1,
       "minutes": 172,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 2,
       "minutes": 172,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 3,
       "minutes": 172,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 4,
       "minutes": 172,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 5,
       "minutes": 172,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 6,
       "minutes": 172,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 7,
       "minutes": 172,
       "human_minutes": 0,
       "cycles": {}
      }
     ],
     "usage": {},
     "cost": 0,
     "session": null,
     "sessions": [
      {
       "id": "c-funnel-tests-plan",
       "role": "planner",
       "n": 1,
       "started_at": "2026-12-29T04:32:43+00:00",
       "state": "ended",
       "model": "claude-sonnet-5-5",
       "context": 18,
       "cost": 0.09,
       "tokens": 48000
      },
      {
       "id": "c-funnel-tests-work",
       "role": "worker",
       "n": 2,
       "started_at": "2026-12-29T05:02:43+00:00",
       "state": "ended",
       "model": "claude-sonnet-5-5",
       "context": 18,
       "cost": 0.09,
       "tokens": 48000
      },
      {
       "id": "c-funnel-tests-r1-review",
       "role": "reviewer",
       "n": 3,
       "started_at": "2026-12-29T06:52:43+00:00",
       "state": "ended",
       "model": "deepseek-v4 · opencode"
      },
      {
       "id": "c-funnel-tests-r1-fix",
       "role": "worker",
       "n": 4,
       "started_at": "2026-12-29T07:07:43+00:00",
       "state": "ended",
       "model": "claude-sonnet-5-5",
       "context": 41,
       "cost": 0.89,
       "tokens": 211000
      },
      {
       "id": "c-funnel-tests-r2-review",
       "role": "reviewer",
       "n": 5,
       "started_at": "2026-12-29T07:27:43+00:00",
       "state": "ended",
       "model": "deepseek-v4 · opencode"
      }
     ],
     "session_steps": {
      "items": [
       {
        "key": "plan",
        "kind": "claude",
        "sid": "c-funnel-tests-plan",
        "role": "planner",
        "step": 1,
        "round": null,
        "half": null,
        "label": "План",
        "started_at": "2026-12-29T04:32:43+00:00",
        "state": "ended"
       },
       {
        "key": "work",
        "kind": "claude",
        "sid": "c-funnel-tests-work",
        "role": "worker",
        "step": 3,
        "round": null,
        "half": null,
        "label": "Реализация",
        "started_at": "2026-12-29T05:02:43+00:00",
        "state": "ended"
       },
       {
        "key": "r1-review",
        "kind": "reviewer",
        "sid": "c-funnel-tests-r1-review",
        "role": "reviewer",
        "step": 5,
        "round": 1,
        "half": "review",
        "label": "р1 · ревью",
        "started_at": "2026-12-29T06:52:43+00:00",
        "state": "ended"
       },
       {
        "key": "r1-fix",
        "kind": "claude",
        "sid": "c-funnel-tests-r1-fix",
        "role": "worker",
        "step": 5,
        "round": 1,
        "half": "fix",
        "label": "р1 · правки",
        "started_at": "2026-12-29T07:07:43+00:00",
        "state": "ended"
       },
       {
        "key": "r2-review",
        "kind": "reviewer",
        "sid": "c-funnel-tests-r2-review",
        "role": "reviewer",
        "step": 5,
        "round": 2,
        "half": "review",
        "label": "р2 · ревью",
        "started_at": "2026-12-29T07:27:43+00:00",
        "state": "ended"
       }
      ],
      "rounds": [
       {
        "n": 1,
        "review": {
         "key": "r1-review",
         "state": "done"
        },
        "fix": {
         "key": "r1-fix",
         "state": "done"
        },
        "approved": false
       },
       {
        "n": 2,
        "review": {
         "key": "r2-review",
         "state": "done"
        },
        "fix": null,
        "approved": true
       }
      ]
     },
     "session_now": null,
     "pending": [],
     "needs": null,
     "action": null,
     "hold": null,
     "limit_hold": null,
     "activity": null,
     "waits_for": [],
     "serve": [],
     "ci": null,
     "ci_checks": null,
     "step_scripts": [],
     "scripts_pending": false,
     "models": {},
     "reviewer_session": null,
     "depends_on": [],
     "state_at": "2026-12-29T07:52:43+00:00",
     "split_of": null,
     "split_into": [],
     "goal": "funnel-dashboard",
     "goal_round": 1,
     "goal_info": null,
     "created_at": "2026-12-29T05:52:43+00:00",
     "updated_at": "2026-12-29T07:52:43+00:00",
     "active_at": "2026-12-29T21:12:43+00:00",
     "open_url": null,
     "launching": false,
     "review_lock": false,
     "amendments": 0,
     "amend_pending": 0,
     "wants_paths": [],
     "questions": [],
     "asks_paths": false
    },
    {
     "id": "weekly-report",
     "title": "Еженедельный отчёт по воронке",
     "state": "merged",
     "label": "смержено",
     "kind": "task",
     "answer": null,
     "stage": 7,
     "skipped": [],
     "complexity": "complex",
     "pr": 303,
     "pr_state": "merged",
     "pr_url": "https://github.com/example/demo/pull/303",
     "rounds": 1,
     "max_rounds": 5,
     "allowed_paths": [],
     "tokens": 0,
     "cycles": {},
     "steps": [
      {
       "step": 0,
       "minutes": 65,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 1,
       "minutes": 65,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 2,
       "minutes": 65,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 3,
       "minutes": 65,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 4,
       "minutes": 65,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 5,
       "minutes": 65,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 6,
       "minutes": 65,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 7,
       "minutes": 65,
       "human_minutes": 0,
       "cycles": {}
      }
     ],
     "usage": {},
     "cost": 0,
     "session": null,
     "sessions": [
      {
       "id": "c-weekly-report-plan",
       "role": "planner",
       "n": 1,
       "started_at": "2026-12-29T19:22:43+00:00",
       "state": "ended",
       "model": "claude-sonnet-5-5",
       "context": 18,
       "cost": 0.09,
       "tokens": 48000
      },
      {
       "id": "c-weekly-report-work",
       "role": "worker",
       "n": 2,
       "started_at": "2026-12-29T19:52:43+00:00",
       "state": "ended",
       "model": "claude-sonnet-5-5",
       "context": 18,
       "cost": 0.09,
       "tokens": 48000
      },
      {
       "id": "c-weekly-report-r1-review",
       "role": "reviewer",
       "n": 3,
       "started_at": "2026-12-29T21:42:43+00:00",
       "state": "ended",
       "model": "deepseek-v4 · opencode"
      },
      {
       "id": "c-weekly-report-r1-fix",
       "role": "worker",
       "n": 4,
       "started_at": "2026-12-29T21:57:43+00:00",
       "state": "ended",
       "model": "claude-sonnet-5-5",
       "context": 41,
       "cost": 0.89,
       "tokens": 211000
      },
      {
       "id": "c-weekly-report-r2-review",
       "role": "reviewer",
       "n": 5,
       "started_at": "2026-12-29T22:17:43+00:00",
       "state": "ended",
       "model": "deepseek-v4 · opencode"
      }
     ],
     "session_steps": {
      "items": [
       {
        "key": "plan",
        "kind": "claude",
        "sid": "c-weekly-report-plan",
        "role": "planner",
        "step": 1,
        "round": null,
        "half": null,
        "label": "План",
        "started_at": "2026-12-29T19:22:43+00:00",
        "state": "ended"
       },
       {
        "key": "work",
        "kind": "claude",
        "sid": "c-weekly-report-work",
        "role": "worker",
        "step": 3,
        "round": null,
        "half": null,
        "label": "Реализация",
        "started_at": "2026-12-29T19:52:43+00:00",
        "state": "ended"
       },
       {
        "key": "r1-review",
        "kind": "reviewer",
        "sid": "c-weekly-report-r1-review",
        "role": "reviewer",
        "step": 5,
        "round": 1,
        "half": "review",
        "label": "р1 · ревью",
        "started_at": "2026-12-29T21:42:43+00:00",
        "state": "ended"
       },
       {
        "key": "r1-fix",
        "kind": "claude",
        "sid": "c-weekly-report-r1-fix",
        "role": "worker",
        "step": 5,
        "round": 1,
        "half": "fix",
        "label": "р1 · правки",
        "started_at": "2026-12-29T21:57:43+00:00",
        "state": "ended"
       },
       {
        "key": "r2-review",
        "kind": "reviewer",
        "sid": "c-weekly-report-r2-review",
        "role": "reviewer",
        "step": 5,
        "round": 2,
        "half": "review",
        "label": "р2 · ревью",
        "started_at": "2026-12-29T22:17:43+00:00",
        "state": "ended"
       }
      ],
      "rounds": [
       {
        "n": 1,
        "review": {
         "key": "r1-review",
         "state": "done"
        },
        "fix": {
         "key": "r1-fix",
         "state": "done"
        },
        "approved": false
       },
       {
        "n": 2,
        "review": {
         "key": "r2-review",
         "state": "done"
        },
        "fix": null,
        "approved": true
       }
      ]
     },
     "session_now": null,
     "pending": [],
     "needs": null,
     "action": null,
     "hold": null,
     "limit_hold": null,
     "activity": null,
     "waits_for": [],
     "serve": [],
     "ci": null,
     "ci_checks": null,
     "step_scripts": [],
     "scripts_pending": false,
     "models": {},
     "reviewer_session": null,
     "depends_on": [],
     "state_at": "2026-12-29T22:42:43+00:00",
     "split_of": null,
     "split_into": [],
     "goal": "funnel-dashboard",
     "goal_round": 2,
     "goal_info": null,
     "created_at": "2026-12-29T20:12:43+00:00",
     "updated_at": "2026-12-29T22:42:43+00:00",
     "active_at": "2026-12-30T01:59:43+00:00",
     "open_url": null,
     "launching": false,
     "review_lock": false,
     "amendments": 0,
     "amend_pending": 0,
     "wants_paths": [],
     "questions": [],
     "asks_paths": false
    },
    {
     "id": "funnel-sql",
     "title": "SQL витрины для дашборда воронки",
     "state": "merged",
     "label": "смержено",
     "kind": "task",
     "answer": null,
     "stage": 7,
     "skipped": [],
     "complexity": "complex",
     "pr": 304,
     "pr_state": "merged",
     "pr_url": "https://github.com/example/demo/pull/304",
     "rounds": 1,
     "max_rounds": 5,
     "allowed_paths": [],
     "tokens": 0,
     "cycles": {},
     "steps": [
      {
       "step": 0,
       "minutes": 62,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 1,
       "minutes": 62,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 2,
       "minutes": 62,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 3,
       "minutes": 62,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 4,
       "minutes": 62,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 5,
       "minutes": 62,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 6,
       "minutes": 62,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 7,
       "minutes": 62,
       "human_minutes": 0,
       "cycles": {}
      }
     ],
     "usage": {},
     "cost": 0,
     "session": null,
     "sessions": [
      {
       "id": "c-funnel-sql-plan",
       "role": "planner",
       "n": 1,
       "started_at": "2026-12-29T19:42:43+00:00",
       "state": "ended",
       "model": "claude-sonnet-5-5",
       "context": 18,
       "cost": 0.09,
       "tokens": 48000
      },
      {
       "id": "c-funnel-sql-work",
       "role": "worker",
       "n": 2,
       "started_at": "2026-12-29T20:12:43+00:00",
       "state": "ended",
       "model": "claude-sonnet-5-5",
       "context": 18,
       "cost": 0.09,
       "tokens": 48000
      },
      {
       "id": "c-funnel-sql-r1-review",
       "role": "reviewer",
       "n": 3,
       "started_at": "2026-12-29T22:02:43+00:00",
       "state": "ended",
       "model": "deepseek-v4 · opencode"
      },
      {
       "id": "c-funnel-sql-r1-fix",
       "role": "worker",
       "n": 4,
       "started_at": "2026-12-29T22:17:43+00:00",
       "state": "ended",
       "model": "claude-sonnet-5-5",
       "context": 41,
       "cost": 0.89,
       "tokens": 211000
      },
      {
       "id": "c-funnel-sql-r2-review",
       "role": "reviewer",
       "n": 5,
       "started_at": "2026-12-29T22:37:43+00:00",
       "state": "ended",
       "model": "deepseek-v4 · opencode"
      }
     ],
     "session_steps": {
      "items": [
       {
        "key": "plan",
        "kind": "claude",
        "sid": "c-funnel-sql-plan",
        "role": "planner",
        "step": 1,
        "round": null,
        "half": null,
        "label": "План",
        "started_at": "2026-12-29T19:42:43+00:00",
        "state": "ended"
       },
       {
        "key": "work",
        "kind": "claude",
        "sid": "c-funnel-sql-work",
        "role": "worker",
        "step": 3,
        "round": null,
        "half": null,
        "label": "Реализация",
        "started_at": "2026-12-29T20:12:43+00:00",
        "state": "ended"
       },
       {
        "key": "r1-review",
        "kind": "reviewer",
        "sid": "c-funnel-sql-r1-review",
        "role": "reviewer",
        "step": 5,
        "round": 1,
        "half": "review",
        "label": "р1 · ревью",
        "started_at": "2026-12-29T22:02:43+00:00",
        "state": "ended"
       },
       {
        "key": "r1-fix",
        "kind": "claude",
        "sid": "c-funnel-sql-r1-fix",
        "role": "worker",
        "step": 5,
        "round": 1,
        "half": "fix",
        "label": "р1 · правки",
        "started_at": "2026-12-29T22:17:43+00:00",
        "state": "ended"
       },
       {
        "key": "r2-review",
        "kind": "reviewer",
        "sid": "c-funnel-sql-r2-review",
        "role": "reviewer",
        "step": 5,
        "round": 2,
        "half": "review",
        "label": "р2 · ревью",
        "started_at": "2026-12-29T22:37:43+00:00",
        "state": "ended"
       }
      ],
      "rounds": [
       {
        "n": 1,
        "review": {
         "key": "r1-review",
         "state": "done"
        },
        "fix": {
         "key": "r1-fix",
         "state": "done"
        },
        "approved": false
       },
       {
        "n": 2,
        "review": {
         "key": "r2-review",
         "state": "done"
        },
        "fix": null,
        "approved": true
       }
      ]
     },
     "session_now": null,
     "pending": [],
     "needs": null,
     "action": null,
     "hold": null,
     "limit_hold": null,
     "activity": null,
     "waits_for": [],
     "serve": [],
     "ci": null,
     "ci_checks": null,
     "step_scripts": [],
     "scripts_pending": false,
     "models": {},
     "reviewer_session": null,
     "depends_on": [],
     "state_at": "2026-12-29T23:02:43+00:00",
     "split_of": null,
     "split_into": [],
     "goal": "funnel-dashboard",
     "goal_round": 2,
     "goal_info": null,
     "created_at": "2026-12-29T20:32:43+00:00",
     "updated_at": "2026-12-29T23:02:43+00:00",
     "active_at": "2026-12-30T02:06:43+00:00",
     "open_url": null,
     "launching": false,
     "review_lock": false,
     "amendments": 0,
     "amend_pending": 0,
     "wants_paths": [],
     "questions": [],
     "asks_paths": false
    },
    {
     "id": "funnel-page",
     "title": "Страница дашборда воронки",
     "state": "merged",
     "label": "смержено",
     "kind": "task",
     "answer": null,
     "stage": 7,
     "skipped": [],
     "complexity": "complex",
     "pr": 305,
     "pr_state": "merged",
     "pr_url": "https://github.com/example/demo/pull/305",
     "rounds": 1,
     "max_rounds": 5,
     "allowed_paths": [],
     "tokens": 0,
     "cycles": {},
     "steps": [
      {
       "step": 0,
       "minutes": 40,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 1,
       "minutes": 40,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 2,
       "minutes": 40,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 3,
       "minutes": 40,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 4,
       "minutes": 40,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 5,
       "minutes": 40,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 6,
       "minutes": 40,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 7,
       "minutes": 40,
       "human_minutes": 0,
       "cycles": {}
      }
     ],
     "usage": {},
     "cost": 0,
     "session": null,
     "sessions": [
      {
       "id": "c-funnel-page-plan",
       "role": "planner",
       "n": 1,
       "started_at": "2026-12-29T22:52:43+00:00",
       "state": "ended",
       "model": "claude-sonnet-5-5",
       "context": 18,
       "cost": 0.09,
       "tokens": 48000
      },
      {
       "id": "c-funnel-page-work",
       "role": "worker",
       "n": 2,
       "started_at": "2026-12-29T23:22:43+00:00",
       "state": "ended",
       "model": "claude-sonnet-5-5",
       "context": 18,
       "cost": 0.09,
       "tokens": 48000
      },
      {
       "id": "c-funnel-page-r1-review",
       "role": "reviewer",
       "n": 3,
       "started_at": "2026-12-30T01:12:43+00:00",
       "state": "ended",
       "model": "deepseek-v4 · opencode"
      },
      {
       "id": "c-funnel-page-r1-fix",
       "role": "worker",
       "n": 4,
       "started_at": "2026-12-30T01:27:43+00:00",
       "state": "ended",
       "model": "claude-sonnet-5-5",
       "context": 41,
       "cost": 0.89,
       "tokens": 211000
      },
      {
       "id": "c-funnel-page-r2-review",
       "role": "reviewer",
       "n": 5,
       "started_at": "2026-12-30T01:47:43+00:00",
       "state": "ended",
       "model": "deepseek-v4 · opencode"
      }
     ],
     "session_steps": {
      "items": [
       {
        "key": "plan",
        "kind": "claude",
        "sid": "c-funnel-page-plan",
        "role": "planner",
        "step": 1,
        "round": null,
        "half": null,
        "label": "План",
        "started_at": "2026-12-29T22:52:43+00:00",
        "state": "ended"
       },
       {
        "key": "work",
        "kind": "claude",
        "sid": "c-funnel-page-work",
        "role": "worker",
        "step": 3,
        "round": null,
        "half": null,
        "label": "Реализация",
        "started_at": "2026-12-29T23:22:43+00:00",
        "state": "ended"
       },
       {
        "key": "r1-review",
        "kind": "reviewer",
        "sid": "c-funnel-page-r1-review",
        "role": "reviewer",
        "step": 5,
        "round": 1,
        "half": "review",
        "label": "р1 · ревью",
        "started_at": "2026-12-30T01:12:43+00:00",
        "state": "ended"
       },
       {
        "key": "r1-fix",
        "kind": "claude",
        "sid": "c-funnel-page-r1-fix",
        "role": "worker",
        "step": 5,
        "round": 1,
        "half": "fix",
        "label": "р1 · правки",
        "started_at": "2026-12-30T01:27:43+00:00",
        "state": "ended"
       },
       {
        "key": "r2-review",
        "kind": "reviewer",
        "sid": "c-funnel-page-r2-review",
        "role": "reviewer",
        "step": 5,
        "round": 2,
        "half": "review",
        "label": "р2 · ревью",
        "started_at": "2026-12-30T01:47:43+00:00",
        "state": "ended"
       }
      ],
      "rounds": [
       {
        "n": 1,
        "review": {
         "key": "r1-review",
         "state": "done"
        },
        "fix": {
         "key": "r1-fix",
         "state": "done"
        },
        "approved": false
       },
       {
        "n": 2,
        "review": {
         "key": "r2-review",
         "state": "done"
        },
        "fix": null,
        "approved": true
       }
      ]
     },
     "session_now": null,
     "pending": [],
     "needs": null,
     "action": null,
     "hold": null,
     "limit_hold": null,
     "activity": null,
     "waits_for": [],
     "serve": [],
     "ci": null,
     "ci_checks": null,
     "step_scripts": [],
     "scripts_pending": false,
     "models": {},
     "reviewer_session": null,
     "depends_on": [],
     "state_at": "2026-12-30T02:12:43+00:00",
     "split_of": null,
     "split_into": [],
     "goal": "funnel-dashboard",
     "goal_round": 3,
     "goal_info": null,
     "created_at": "2026-12-29T23:32:43+00:00",
     "updated_at": "2026-12-30T02:12:43+00:00",
     "active_at": "2026-12-30T03:06:43+00:00",
     "open_url": null,
     "launching": false,
     "review_lock": false,
     "amendments": 0,
     "amend_pending": 0,
     "wants_paths": [],
     "questions": [],
     "asks_paths": false
    },
    {
     "id": "funnel-alerts",
     "title": "Алерты при падении конверсии",
     "state": "merged",
     "label": "смержено",
     "kind": "task",
     "answer": null,
     "stage": 7,
     "skipped": [],
     "complexity": "complex",
     "pr": 306,
     "pr_state": "merged",
     "pr_url": "https://github.com/example/demo/pull/306",
     "rounds": 1,
     "max_rounds": 5,
     "allowed_paths": [],
     "tokens": 0,
     "cycles": {},
     "steps": [
      {
       "step": 0,
       "minutes": 37,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 1,
       "minutes": 37,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 2,
       "minutes": 37,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 3,
       "minutes": 37,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 4,
       "minutes": 37,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 5,
       "minutes": 37,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 6,
       "minutes": 37,
       "human_minutes": 0,
       "cycles": {}
      },
      {
       "step": 7,
       "minutes": 37,
       "human_minutes": 0,
       "cycles": {}
      }
     ],
     "usage": {},
     "cost": 0,
     "session": null,
     "sessions": [
      {
       "id": "c-funnel-alerts-plan",
       "role": "planner",
       "n": 1,
       "started_at": "2026-12-29T23:20:43+00:00",
       "state": "ended",
       "model": "claude-sonnet-5-5",
       "context": 18,
       "cost": 0.09,
       "tokens": 48000
      },
      {
       "id": "c-funnel-alerts-work",
       "role": "worker",
       "n": 2,
       "started_at": "2026-12-29T23:50:43+00:00",
       "state": "ended",
       "model": "claude-sonnet-5-5",
       "context": 18,
       "cost": 0.09,
       "tokens": 48000
      },
      {
       "id": "c-funnel-alerts-r1-review",
       "role": "reviewer",
       "n": 3,
       "started_at": "2026-12-30T01:40:43+00:00",
       "state": "ended",
       "model": "deepseek-v4 · opencode"
      },
      {
       "id": "c-funnel-alerts-r1-fix",
       "role": "worker",
       "n": 4,
       "started_at": "2026-12-30T01:55:43+00:00",
       "state": "ended",
       "model": "claude-sonnet-5-5",
       "context": 41,
       "cost": 0.89,
       "tokens": 211000
      },
      {
       "id": "c-funnel-alerts-r2-review",
       "role": "reviewer",
       "n": 5,
       "started_at": "2026-12-30T02:15:43+00:00",
       "state": "ended",
       "model": "deepseek-v4 · opencode"
      }
     ],
     "session_steps": {
      "items": [
       {
        "key": "plan",
        "kind": "claude",
        "sid": "c-funnel-alerts-plan",
        "role": "planner",
        "step": 1,
        "round": null,
        "half": null,
        "label": "План",
        "started_at": "2026-12-29T23:20:43+00:00",
        "state": "ended"
       },
       {
        "key": "work",
        "kind": "claude",
        "sid": "c-funnel-alerts-work",
        "role": "worker",
        "step": 3,
        "round": null,
        "half": null,
        "label": "Реализация",
        "started_at": "2026-12-29T23:50:43+00:00",
        "state": "ended"
       },
       {
        "key": "r1-review",
        "kind": "reviewer",
        "sid": "c-funnel-alerts-r1-review",
        "role": "reviewer",
        "step": 5,
        "round": 1,
        "half": "review",
        "label": "р1 · ревью",
        "started_at": "2026-12-30T01:40:43+00:00",
        "state": "ended"
       },
       {
        "key": "r1-fix",
        "kind": "claude",
        "sid": "c-funnel-alerts-r1-fix",
        "role": "worker",
        "step": 5,
        "round": 1,
        "half": "fix",
        "label": "р1 · правки",
        "started_at": "2026-12-30T01:55:43+00:00",
        "state": "ended"
       },
       {
        "key": "r2-review",
        "kind": "reviewer",
        "sid": "c-funnel-alerts-r2-review",
        "role": "reviewer",
        "step": 5,
        "round": 2,
        "half": "review",
        "label": "р2 · ревью",
        "started_at": "2026-12-30T02:15:43+00:00",
        "state": "ended"
       }
      ],
      "rounds": [
       {
        "n": 1,
        "review": {
         "key": "r1-review",
         "state": "done"
        },
        "fix": {
         "key": "r1-fix",
         "state": "done"
        },
        "approved": false
       },
       {
        "n": 2,
        "review": {
         "key": "r2-review",
         "state": "done"
        },
        "fix": null,
        "approved": true
       }
      ]
     },
     "session_now": null,
     "pending": [],
     "needs": null,
     "action": null,
     "hold": null,
     "limit_hold": null,
     "activity": null,
     "waits_for": [],
     "serve": [],
     "ci": null,
     "ci_checks": null,
     "step_scripts": [],
     "scripts_pending": false,
     "models": {},
     "reviewer_session": null,
     "depends_on": [],
     "state_at": "2026-12-30T02:40:43+00:00",
     "split_of": null,
     "split_into": [],
     "goal": "funnel-dashboard",
     "goal_round": 3,
     "goal_info": null,
     "created_at": "2026-12-29T23:52:43+00:00",
     "updated_at": "2026-12-30T02:40:43+00:00",
     "active_at": "2026-12-30T03:12:43+00:00",
     "open_url": null,
     "launching": false,
     "review_lock": false,
     "amendments": 0,
     "amend_pending": 0,
     "wants_paths": [],
     "questions": [],
     "asks_paths": false
    }
   ],
   "events": [],
   "now": "2026-12-30T04:52:43+00:00",
   "stats": null,
   "folders": [
    {
     "path": "D:\\data\\crm-exports",
     "label": "Выгрузки CRM",
     "description": "Сырые выгрузки CRM за 2026 — образцы для тестов витрины",
     "access": "read",
     "roles": [
      "planner",
      "worker",
      "reviewer"
     ],
     "status": "ok",
     "files": 240,
     "files_capped": false,
     "modified": "2026-12-28T02:52:43+00:00"
    },
    {
     "path": "D:\\specs\\funnel-metrics",
     "label": "Спека метрик",
     "description": "Определения метрик воронки",
     "access": "read",
     "roles": [
      "planner",
      "worker",
      "reviewer"
     ],
     "status": "missing",
     "files": 0,
     "files_capped": false,
     "modified": null
    }
   ]
  }
 ]
} satisfies PanelState as PanelState;
