<script lang="ts">
  import { getPanel } from "../../../lib/panel.svelte.ts";
  import { tools } from "../tools.svelte.ts";
  import PluginLog from "./PluginLog.svelte";
  import { appPlugins } from "./plugins.svelte.ts";
  import PluginsSettings from "./PluginsSettings.svelte";

  const app = appPlugins(getPanel());
  const clis = tools(getPanel());
</script>

<PluginsSettings plugins={app.answer?.plugins ?? null} offered={app.answer?.offered} sources={app.answer?.sources} error={app.error} busy={[...app.busy]} consent={app.consent}
  onenable={app.enable} onrestart={app.restart} onlog={app.openLog} onremove={app.remove} onlimit={app.setTaskLimit} tools={clis.list} toolsError={clis.error} onagentcli={app.setAgentCli}
  onprepare={app.prepare} onagree={app.agree} ondecline={app.close} onrefresh={app.refresh} onaddsource={app.addSource} onremovesource={app.removeSource} />
{#if app.log}<PluginLog name={app.log.name} text={app.log.text} onrefresh={() => app.openLog(app.log!.id)} onclose={() => (app.log = null)} />{/if}
