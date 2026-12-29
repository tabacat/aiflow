---
name: ui
description: Open the takt panel in the browser — the task board, what waits for the user, queue events.
---
Run `takt ui --open --detach`. It starts the takt service if necessary and opens the panel
in a separate window, signed in. Tell the user the panel address in one line. If the user wants the panel
in another browser, or a browser asks for a sign-in, run `takt ui` and give the user the one-time
sign-in link that it prints.
