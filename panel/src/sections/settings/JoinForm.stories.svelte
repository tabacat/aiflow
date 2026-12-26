<script module lang="ts">
  import { defineMeta } from "@storybook/svelte-vite";
  import JoinForm from "./JoinForm.svelte";

  const { Story } = defineMeta({ title: "Sections/Settings/Connect to a server", component: JoinForm, args: { onjoin: () => undefined } });
  const typed = { address: "https://aiflow.example.com", code: "7KQ2-M9XD-4TRB-W3HE" };
</script>

<Story name="Empty" />
<Story name="Filled in" args={typed} />
<Story name="Connecting" args={{ ...typed, joining: true }} />
<Story name="Error" args={{ ...typed, error: "The code is not valid or has expired: make a new one on the server." }} />
<Story name="Server not confirmed" args={{ ...typed, error: "The server did not confirm the code: the address may lead to another server. The computer is not connected." }} />
<Story name="Connect again" args={{ address: "https://aiflow.example.com", again: true }} />
