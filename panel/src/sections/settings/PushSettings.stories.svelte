<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import { T } from "../../lib/lang.svelte.ts";
  import PushSettings, { type PushChoice } from "./PushSettings.svelte";
  import SettingCard from "./SettingCard.svelte";

  const AT = Date.UTC(2026, 11, 27, 9, 30, 5);
  const nothing = () => undefined;
  const { Story } = defineMeta({
    title: "Sections/Settings/Notifications of this device",
    component: PushSettings,
    render: template,
    args: { state: "on", onenable: nothing, ondisable: nothing, ontest: nothing, onchoose: nothing },
  });
  const waits: PushChoice = { events: ["question", "plan", "human", "failure"], projects: null };
  const projects = [
    { key: "node1/webshop", name: "webshop", computer: "desktop" },
    { key: "node1/shared-lib", name: "shared-lib", computer: "desktop" },
    { key: "node2/webshop", name: "webshop", computer: "laptop" },
  ];
</script>

{#snippet template(args: import("svelte").ComponentProps<typeof PushSettings>)}
  <SettingCard id="settings-push" title={T("Уведомления на этом устройстве", "Notifications on this device")}><PushSettings {...args} /></SettingCard>
{/snippet}

<Story name="Off" args={{ state: "off" }} />
<Story name="Turning on" args={{ state: "off", busy: "on" }} />
<Story name="On" args={{ choice: waits, projects }} />
<Story name="Chosen projects" args={{ choice: { ...waits, projects: ["node1/webshop"] }, projects }} />
<Story name="No projects yet" args={{ choice: { ...waits, projects: [] } }} />
<Story name="Test sent" args={{ choice: waits, projects, note: "Отправлено. Нажмите в уведомлении «Проверить кнопку». Если не нажимать, через минуту оно должно исчезнуть само." }} />
<Story name="Test shown, no close yet" args={{ choice: waits, projects, log: { test: AT, close: null, read: AT + 40_000 } }} />
<Story name="Test closed" args={{ choice: waits, projects, log: { test: AT, close: { at: AT + 61_000, tag: "test", all: ["test", "node1/webshop|fix-login"], found: 1, left: 0, later: 0 }, read: AT + 90_000 } }} />
<Story name="Loading" args={{ state: "loading" }} />
<Story name="Blocked in the browser" args={{ state: "blocked" }} />
<Story name="Browser without notifications" args={{ state: "unsupported" }} />
<Story name="Error" args={{ state: "off", error: "Сервер не принял подписку: push-служба updates.example.com не в списке разрешённых." }} />
