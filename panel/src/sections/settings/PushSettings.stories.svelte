<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import { T } from "../../lib/lang.svelte.ts";
  import PushSettings, { type PushChoice } from "./PushSettings.svelte";
  import SettingCard from "./SettingCard.svelte";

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
<Story name="Test sent" args={{ choice: waits, projects, note: "Отправлено. Нажмите в уведомлении «Проверить кнопку». Если не нажимать, через минуту оно без звука сменится на «Проверка закончена»." }} />
<Story name="Loading" args={{ state: "loading" }} />
<Story name="Blocked in the browser" args={{ state: "blocked" }} />
<Story name="Browser without notifications" args={{ state: "unsupported" }} />
<Story name="Error" args={{ state: "off", error: "Сервер не принял подписку: push-служба updates.example.com не в списке разрешённых." }} />
